using LibBSP;
using System;
using System.Globalization;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Collections;
using System.Xml.Linq;
using BSPConvert.Lib.Source;
using BSPConvert.Lib.Vis;

using Plane = System.Numerics.Plane;
using Vector3 = System.Numerics.Vector3;
using Vector2 = System.Numerics.Vector2;

namespace BSPConvert.Lib
{
	public class Q3ConverterOptions
	{
		public bool noToolDisplacements;
		public bool patchesAsPrimitives;
		private int displacementPower = 2;
		// The lowest power of --patchdisps displacements; see Q3Converter.SetDisplacementPatchPowers
		public int DisplacementPower
		{
			get { return displacementPower; }
			set { displacementPower = Math.Clamp(value, 2, 4); }
		}
		// Duplicate Quake 3 lava brushes (CONTENTS_LAVA) into trigger_hurt volumes so players are
		// killed/respawned on contact. See Q3Converter.ConvertLavaTriggers.
		public bool lavaTriggers;
		// Quake 3 fog brushes are converted by default: the default path (useObbFog = false) tags each fog brush
		// CONTENTS_FOG and drops its faces (nodraw). The engine composites a depth-clipped fog overlay for the
		// volume, reading the appearance from the brush's Fog material. See Q3Converter.ConvertPolygon / ConvertBrushes.
		// Use the legacy obb_volumefog entity path instead of the Fog shader. obb_volumefog is a froxel
		// volumetric that handles arbitrary brush shapes but flickers on thin volumes; kept behind this
		// flag for now. See Q3Converter.ConvertObbFog.
		public bool useObbFog;
		// Minimum vertical (Z) height, in units, for converted fog volumes. Thin fog layers are expanded
		// downward to this height so they span enough view froxels to reduce flickering. obb-fog only.
		// See ConvertObbFog.
		public float fogMinHeight;
		// Skip generating the fog overlay face for fog shaders with visible stages (e.g. the scrolling
		// clouds on textures/sfx/hellfog); the fog brush face is just dropped instead. See TryCreateFogOverlayFace.
		public bool noFogOverlay;
		// For maps with different cpm/vq3 entities, which entities to use when played in non-defrag modes ("cpm" or "vq3")
		public string offModeEntityFallback;
		// When set, applies Quake 3's hue-preserving overbright clamp to lightmap luxels (flattens
		// over-bright highlights toward white). Off by default. See ColorUtil.ConvertQ3LightmapToColorRGBExp32.
		public bool clampOverbright;
		// The Quake 3 video settings (r_gamma, r_mapOverBrightBits) the map's lightmaps and light grid are matched to
		public Q3Brightness brightness = new Q3Brightness();
		// Settings for baking Q3 multi-pass scrolling shaders (e.g. liquids water) into looping animated
		// flipbook VTFs. See FlipbookConverter.
		public FlipbookOptions flipbook = new FlipbookOptions();
		// The Quake 3 mod (a folder of Q3Mods, e.g. missionpack for Team Arena) whose content maps use besides Quake 3's,
		// or Q3Mods.BaseGame (baseq3) for Quake 3's alone. Null detects it from the textures the maps use, see Q3Mods.Detect.
		public string? mod;
		// How the visibility of maps compiled without it is computed, and the vvis.exe that does it (null finds
		// Momentum Mod's, see MomentumTools.Find)
		public VisMode vis = VisMode.Auto;
		public string? vvisPath;
	}

	// Converts Quake 3 BSPs (see IEngineConverter). Shaders and external lightmaps are loaded once per input
	// file and shared by every BSP it contains.
	public class Q3Converter : IEngineConverter
	{
		private BSPConverterOptions options;
		private ILogger logger;
		private ProgressTracker progress;

		private BSP quakeBsp;
		private SourceBspBuilder builder;
		private BSP sourceBsp; // builder.Bsp

		private ContentManager contentManager;

		private Dictionary<string, Shader> shaderDict = new Dictionary<string, Shader>();
		private IReadOnlySet<string> referencedTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // Texture paths the generated materials use, so unused pk3 images (lightmaps, levelshots) aren't converted/embedded
		private Dictionary<string, LightmapData> externalLightmaps = new Dictionary<string, LightmapData>();
		private Dictionary<int, int> invisibleDispTexDataByFlags = new Dictionary<int, int>(); // Maps a physics surface-flag set to its invisible-displacement texdata variant
		private Dictionary<int, int[]> splitFaceDict = new Dictionary<int, int[]>(); // Maps the original face index to the new face indices split by triangles
		private Dictionary<int, Texture> fogBrushSideTexture = new Dictionary<int, Texture>(); // Maps a fog brush's side index to the brush's fog texture, so every side carries the fog material
		private HashSet<int> brushModelPatchFaces = new HashSet<int>(); // Converted without collision (see MarkBrushModelPatchFaces)
		private Dictionary<int, int> patchPowers = new Dictionary<int, int>(); // Q3 patch face index -> --patchdisps displacement power of its sub-patches (see SetDisplacementPatchPowers)
		private Dictionary<int, PatchGrid> patchGrids = new Dictionary<int, PatchGrid>(); // Q3 patch face index -> its primitive and collision grid (see ComputePatchGrids)
		private Dictionary<int, VertexLitLightmap> vertexLitLightmaps = new Dictionary<int, VertexLitLightmap>(); // Q3 face index -> lightmap baked from its vertex colors (see BakeVertexLitLightmaps)
		private SkyboxSwapPlan? skyboxSwapPlan; // Multi-skybox swap regions for the current map (see ConvertSkyboxSwappers)

		// TODO: Replace weapon clip textures
		private static readonly Dictionary<string, string> replacementTextures = new Dictionary<string, string>()
		{
			{ "textures/common/caulk", "tools/toolsnodraw" },
			{ "textures/common/nodraw", "tools/toolsnodraw" },
			{ "textures/common/clip", "tools/toolsplayerclip" },
			{ "textures/common/full_clip", "tools/clip" },
			{ "textures/common/trigger", "tools/toolstrigger" },
			{ "textures/common/hint", "tools/toolshint" },
			{ "textures/common/skip", "tools/toolsskip" },
			{ "textures/common/areaportal", "tools/toolsareaportal" },
			{ "textures/common/weapclip", "tools/toolsblockbullets" }
		};

		private const int Q3_LIGHTMAP_SIZE = 128;
		// Border of duplicated edge luxels added around each face's lightmap block so bilinear filtering
		// at a face's edge samples its own (duplicated) edge color instead of bleeding in the adjacent
		// block packed next to it in the lightmap atlas page.
		private const int LIGHTMAP_BORDER = 1;
		// Maximum luxel extent, per axis, of a face's stored lightmap size (LightmapSize). The Source engine
		// fatally errors ("Bad surface extents") if a face's stored lightmap extent exceeds
		// MAX_BRUSH_LIGHTMAP_SIZE (1024), and the lightmap page it packs into is only 2048x1024 - the engine
		// allocates (extent + 1) luxels, so the page height caps the stored extent at 1023. Maps compiled with
		// large external lightmap atlases (e.g. 2048x2048) can give a single large surface a luxel block bigger
		// than this, so GetFaceLightmapBlock downscales such blocks to fit.
		private const int MAX_LIGHTMAP_EXTENT = 1023;
		// Units between the luxels of patch lightmaps baked from vertex colors (q3map2's default sample size)
		private const float VERTEX_LIT_LUXEL_SIZE = 16f;
		// vbsp's MAXEDGES; the engine drops decals on faces over 48 verts
		private const int MAX_FACE_EDGES = 32;
		private const string invisibleDisplacementTexture = "tools/toolsinvisibledisplacement";
		private const int MIN_DISP_POWER = 2;
		private const int MAX_DISP_POWER = 4;
		private const int MIN_DISP_CELLS = 1 << MIN_DISP_POWER;
		private const int PATCH_PARAM_SCALE = 64;

		// A patch's grid columns (u) and rows (v) as sorted parameters in 1/PATCH_PARAM_SCALE of a sub-patch
		private sealed record PatchGrid(List<int> u, List<int> v);
		private readonly record struct PatchEdge(int patch, bool alongV, int span, bool reversed);

		// Quake 3 base game content (pak0.pk3 extracted by the user), used for assets maps reference without bundling
		private static readonly string q3ContentDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Q3Content");
		// Optional user-managed folder for third-party map assets (textures/scripts the map
		// depends on but doesn't bundle). Searched after Q3Content to resolve external dependencies.
		private static readonly string customContentDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CustomContent");
		// Content of Quake 3 mods (Team Arena...), a folder per mod, see Q3Mods
		private static readonly string q3ModsDir = Q3Mods.DefaultDirectory;

		// The map's, Quake 3's, its mod's and CustomContent's files, in the order the engine searches them
		private Q3SearchPath searchPath;

		public Q3Converter(BSPConverterOptions options, ILogger logger, ProgressTracker progress, ContentManager contentManager)
		{
			this.options = options;
			this.logger = logger;
			this.progress = progress;
			this.contentManager = contentManager;

			CheckQ3Content();

			searchPath = CreateSearchPath();
			shaderDict = LoadShaderDictionary();
			externalLightmaps = LoadExternalLightmaps();
		}

		public void Convert(BSP inputBsp, SourceBspBuilder output)
		{
			ClearDictionaries();

			quakeBsp = inputBsp;
			builder = output;
			sourceBsp = output.Bsp;

			progress.Stage("Preparing", 0.02f);
			WarnMissingTextures();
			ScaleQuakeBsp(options.scale);

			MarkBrushModelPatchFaces();
			ComputePatchGrids();
			ReplaceToolTextures();
			PrepareAssets();
			CreatePakFile();

			// Which materials bake flipbooks is known up front, but not which textures the materials use, so the rest
			// is guessed from the map's texture count until it is
			var materialConverter = CreateMaterialConverter();
			var materialSeconds = EstimateMaterialSeconds(materialConverter);
			var restSeconds = quakeBsp.Textures.Count * GuessedSecondsPerTexture + OtherSeconds;
			var materialShare = 0.98f * materialSeconds / (materialSeconds + restSeconds);
			progress.Stage("Converting materials", materialShare);
			ConvertMaterials(materialConverter);

			var textureConverter = CreateTextureConverter();
			var shares = EstimateStageShares(textureConverter.EstimatedSeconds, 0.98f - materialShare);
			progress.Stage("Converting textures", shares.textures);
			textureConverter.Convert();

			progress.Stage("Converting entities", shares.entities);
			ConvertEntities();
			progress.Stage("Converting sounds", shares.sounds);
			ConvertSounds();

			progress.Stage("Converting geometry", shares.geometry);
			ConvertTextures();
			ConvertPlanes();
			BakeVertexLitLightmaps();
			//ConvertFaces_SplitFaces();
			ConvertFaces();
			ConvertLeaves_SplitFaces();
			ConvertLeafFaces_SplitFaces();
			//ConvertLeaves();
			//ConvertLeafFaces();
			ConvertLeafBrushes();
			ConvertNodes();
			ConvertModels();
			ConvertBrushes();
			ConvertBrushSides();
			if (options.q3.useObbFog)
				ConvertObbFog();
			ConvertFuncDoorTriggers();
			ConvertSkyboxSwappers();
			if (options.q3.lavaTriggers)
				ConvertLavaTriggers();
			builder.AddDisplacementPhysicsWithoutHulls();
			logger.Log($"Converted {sourceBsp.Faces.Count} faces and {sourceBsp.Brushes.Count} brushes");

			progress.Stage("Converting lightmaps", shares.lightmaps);
			ConvertLightmaps();

			// Must be called after all leaves have been created
			progress.Stage("Converting light grid", shares.lightGrid);
			ConvertLightGrid();

			builder.AddPlaceholderArea();
			builder.AddPlaceholderAreaPortal();
			builder.AddPlaceholderWorldLight();

			// Last, since vvis reads the finished BSP
			progress.Stage(GeneratesVisData ? "Computing visibility" : "Converting visibility", shares.visibility);
			ConvertVisData();
		}

		private void ClearDictionaries()
		{
			splitFaceDict.Clear();
			fogBrushSideTexture.Clear();
			invisibleDispTexDataByFlags.Clear();
			brushModelPatchFaces.Clear();
			patchPowers.Clear();
			patchGrids.Clear();
			vertexLitLightmaps.Clear();
		}

		// Uniformly scales the Quake BSP's geometry in place before conversion, so every downstream
		// Convert* step (which reads positions/bounds straight off quakeBsp) sees already-scaled data.
		// Texture/lightmap UVs are untouched: GetTextureVectorsFromVertices derives Source's texinfo
		// vectors from vertex position deltas, so scaling positions alone makes textures stretch over
		// the larger surfaces (not re-tile) - the same way scaling brush geometry in Hammer would look.
		// Gameplay-tuning values that aren't map geometry (mover speed, wait times, jump/teleport speed,
		// hardcoded Source-side offsets) are intentionally left alone; only "height"/"lip", which are
		// world-unit distances tied directly to brush dimensions, are scaled to match.
		private void ScaleQuakeBsp(float scale)
		{
			if (scale == 1f)
				return;

			for (var i = 0; i < quakeBsp.Vertices.Count; i++)
			{
				var vertex = quakeBsp.Vertices[i];
				vertex.position *= scale;
				quakeBsp.Vertices[i] = vertex;
			}

			for (var i = 0; i < quakeBsp.Planes.Count; i++)
			{
				var plane = quakeBsp.Planes[i];
				plane.Distance *= scale;
			}

			for (var i = 0; i < quakeBsp.Models.Count; i++)
			{
				var model = quakeBsp.Models[i];
				model.Minimums *= scale;
				model.Maximums *= scale;
			}

			for (var i = 0; i < quakeBsp.Nodes.Count; i++)
			{
				var node = quakeBsp.Nodes[i];
				node.Minimums *= scale;
				node.Maximums *= scale;
			}

			for (var i = 0; i < quakeBsp.Leaves.Count; i++)
			{
				var leaf = quakeBsp.Leaves[i];
				leaf.Minimums *= scale;
				leaf.Maximums *= scale;
			}

			foreach (var entity in quakeBsp.Entities)
				ScaleEntity(entity, scale);
		}

		private static void ScaleEntity(Entity entity, float scale)
		{
			if (entity.ContainsKey("origin"))
				entity.Origin *= scale;

			// func_plat's "height" and func_plat/func_door/func_button's "lip" are world-unit distances
			// measured against the brush model's own (now-scaled) bounds - see EntityConverter.ConvertFuncPlat
			// and GetBrushThickness. Without scaling these too, a scaled-up door/plat would stop short of
			// fully opening the doorway.
			ScaleKey(entity, "height", scale);
			ScaleKey(entity, "lip", scale);

			// LightGridConverter re-derives the Q3 light grid's point count from the (now-scaled) world
			// bounds divided by "gridsize"; scaling gridsize by the same factor keeps that count matching
			// the baked LightGrid lump, otherwise ambient lighting silently fails to convert.
			if (entity.ClassName == "worldspawn")
				ScaleVectorKey(entity, "gridsize", scale);
		}

		private static void ScaleKey(Entity entity, string key, float scale)
		{
			if (float.TryParse(entity[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
				entity[key] = (value * scale).ToString(CultureInfo.InvariantCulture);
		}

		private static void ScaleVectorKey(Entity entity, string key, float scale)
		{
			if (string.IsNullOrEmpty(entity[key]))
				return;

			var components = entity[key].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
			for (var i = 0; i < components.Length; i++)
			{
				if (float.TryParse(components[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
					components[i] = (value * scale).ToString(CultureInfo.InvariantCulture);
			}

			entity[key] = string.Join(" ", components);
		}

		private void CheckQ3Content()
		{
			var files = Directory.GetFiles(q3ContentDir, "*.*", SearchOption.AllDirectories);
			if (files.Length <= 1)
				logger.Log($"Warning: {q3ContentDir} is empty, so maps can't use Quake 3's own textures, shaders and sounds (extract baseq3/pak0.pk3 from Quake 3 into it)");
		}

		// The map's content, Quake 3's and the mod's the map needs (options.q3.mod, or the one Q3Mods.Detect finds from
		// the textures every Quake 3 map of the input uses), then CustomContent
		private Q3SearchPath CreateSearchPath()
		{
			var input = Path.GetFileName(options.inputFile);
			var isPk3 = !Path.GetExtension(input).Equals(".bsp", StringComparison.OrdinalIgnoreCase);
			// A .bsp's own files are loose ones next to it
			var map = new Q3ContentFolder(contentManager.ContentDir, isPk3 ? input : null, input, isMap: true);
			var baseGame = new Q3ContentFolder(q3ContentDir, "pak0.pk3", "Q3Content");
			var custom = new Q3ContentFolder(customContentDir, null, "CustomContent");
			var basePath = new Q3SearchPath(map, baseGame, null, custom);

			var requested = options.q3.mod?.Trim();
			if (string.IsNullOrEmpty(requested))
			{
				var textures = contentManager.BSPFiles
					.Where(bsp => bsp.MapType.IsSubtypeOf(MapType.Quake3))
					.SelectMany(bsp => bsp.Textures.Select(texture => texture.Name));
				var mods = Q3Mods.List(q3ModsDir).Select(mod => Q3Mods.GetContentFolder(q3ModsDir, mod));
				var detection = Q3Mods.Detect(textures, basePath, mods);
				if (detection.Mod == null)
					return basePath;

				var name = Path.GetFileName(detection.Mod.Directory);
				var examples = string.Join(", ", detection.TexturesOnlyInMod.Take(3));
				logger.Log($"Using {Q3Mods.GetDisplayName(name)}'s content ({detection.Mod.Description}): {detection.TexturesOnlyInMod.Count} of the textures are only there ({examples}{(detection.TexturesOnlyInMod.Count > 3 ? ", ..." : "")})");
				return new Q3SearchPath(map, baseGame, detection.Mod, custom);
			}

			if (requested.Equals(Q3Mods.BaseGame, StringComparison.OrdinalIgnoreCase))
				return basePath;

			var modDir = Path.Combine(q3ModsDir, requested);
			if (!Directory.Exists(modDir))
			{
				logger.Log($"Warning: {q3ModsDir} has no {requested} folder, so only Quake 3's content is used (extract the mod's pk3s into {modDir})");
				return basePath;
			}

			logger.Log($"Using {Q3Mods.GetDisplayName(requested)}'s content (Q3Mods/{requested})");
			return new Q3SearchPath(map, baseGame, Q3Mods.GetContentFolder(q3ModsDir, requested), custom);
		}

		// Warns about the textures neither the map, Quake 3, its mod nor CustomContent has: the map needs other pk3s (often
		// other maps' textures). Ones the map never draws, like q3map2's compile tool textures and ones only brush sides
		// use, don't matter.
		private void WarnMissingTextures()
		{
			var missing = quakeBsp.Faces
				.Select(face => face.Texture)
				.Where(texture => !((Q3SurfaceFlags)texture.Flags).HasFlag(Q3SurfaceFlags.SURF_NODRAW))
				.Select(texture => Q3ContentFolder.NormalizeTexturePath(texture.Name))
				.Where(texture => texture != "noshader" && !searchPath.Provides(texture))
				.Distinct()
				.Order(StringComparer.Ordinal)
				.ToList();
			if (missing.Count == 0)
				return;

			var game = searchPath.Mod == null ? "Quake 3" : $"Quake 3, {Q3Mods.GetDisplayName(Path.GetFileName(searchPath.Mod.Directory))}";
			logger.Log($"Warning: Textures not found in the map, {game} or CustomContent: {string.Join(", ", missing)}. " +
				$"The map needs other pk3s: download the dependencies https://ws.q3df.org/ lists for {quakeBsp.MapName}, extract them into {customContentDir} and convert it again.");
		}

		private void ReplaceToolTextures()
		{
			for (var i = 0; i < quakeBsp.Textures.Count; i++)
			{
				var texture = quakeBsp.Textures[i];
				if (replacementTextures.TryGetValue(texture.Name, out var replacementTexture))
					texture.Name = replacementTexture;
			}
		}

		private void PrepareAssets()
		{
			// Patches converted to primitives and nodraw patches use invisible displacements for collisions
			if (quakeBsp.Faces.Any(x => x.Type == FaceType.Patch &&
				(options.q3.patchesAsPrimitives || IsNoDrawPatch(x) || x.Texture.Name.StartsWith("tools/", StringComparison.OrdinalIgnoreCase))))
			{
				// Copy invisible displacement assets to content dir
				FileUtil.CopyBuiltinMaterialAsset(Path.Combine("tools", "toolsinvisibledisplacement.vmt"), contentManager.ContentDir);
				FileUtil.CopyBuiltinMaterialAsset(Path.Combine("tools", "toolsinvisibledisplacement.vtf"), contentManager.ContentDir);
			}
		}

		private void CreatePakFile()
		{
			if (options.noPak)
				return;

			builder.CreatePakFile();
		}

		private MaterialConverter CreateMaterialConverter()
		{
			// The default (non-obb) fog path emits Q3 fog shaders as Fog VMTs. The fog brush faces are nodraw, so
			// these aren't drawn as surfaces; the engine reads the material off the CONTENTS_FOG brush for the
			// overlay's fog appearance ($fogcolor / $fogdepthforopaque).
			var generateFogMaterials = !options.q3.useObbFog;
			return new MaterialConverter(contentManager.ContentDir, searchPath, shaderDict, options.q3.flipbook, generateFogMaterials);
		}

		// Roughly how long converting the materials takes: baking a flipbook takes about 10 seconds at the default
		// 16 MB budget (from under a second to a minute, in proportion to its frames' pixels), baking a cloud sky into
		// a skybox about 20, and the other materials next to no time
		private const float FlipbookSecondsPerMegabyte = 0.6f;
		private const float CloudSkySeconds = 20f;
		private const float MaterialSeconds = 0.02f;
		// What the stages after the materials take, guessed from the map's textures before the converted materials
		// tell which images they use (see EstimateStageShares)
		private const float GuessedSecondsPerTexture = 1.5f;
		private const float OtherSeconds = 3f;

		private float GetMaterialSeconds(MaterialConverter materialConverter, string texture)
		{
			return materialConverter.GetBake(texture) switch
			{
				MaterialBake.Flipbook => options.q3.flipbook.byteBudget / (1024f * 1024f) * FlipbookSecondsPerMegabyte,
				MaterialBake.CloudSky => CloudSkySeconds,
				_ => MaterialSeconds
			};
		}

		private float EstimateMaterialSeconds(MaterialConverter materialConverter)
		{
			return quakeBsp.Textures.Sum(texture => GetMaterialSeconds(materialConverter, texture.Name));
		}

		private void ConvertMaterials(MaterialConverter materialConverter)
		{
			// Progress goes by each material's estimated time, since a bake takes far longer than the others, and moves
			// through the bakes as they go
			var seconds = quakeBsp.Textures.Select(texture => GetMaterialSeconds(materialConverter, texture.Name)).ToArray();
			var totalSeconds = Math.Max(seconds.Sum(), 1e-6f);
			var doneSeconds = 0f;
			for (var i = 0; i < quakeBsp.Textures.Count; i++)
			{
				var index = i;
				var start = doneSeconds;
				progress.Item(i, quakeBsp.Textures.Count, start / totalSeconds);
				materialConverter.BakeProgress = bake => progress.Item(index, quakeBsp.Textures.Count, (start + bake * seconds[index]) / totalSeconds);
				materialConverter.Convert(quakeBsp.Textures[i].Name);
				doneSeconds += seconds[i];
			}

			materialConverter.BakeProgress = null;
			var flipbooks = quakeBsp.Textures.Count(texture => materialConverter.GetBake(texture.Name) == MaterialBake.Flipbook);
			logger.Log(flipbooks > 0 ?
				$"Converted {quakeBsp.Textures.Count} materials, baking {flipbooks} animated shaders into flipbooks" :
				$"Converted {quakeBsp.Textures.Count} materials");

			// The texture pass only converts images these materials reference (see TextureConverter).
			referencedTextures = materialConverter.ReferencedTextures;
		}

		private Dictionary<string, Shader> LoadShaderDictionary()
		{
			var loader = new ShaderLoader(searchPath.GetShaderFiles());
			return loader.LoadShaders();
		}

		private Dictionary<string, LightmapData> LoadExternalLightmaps()
		{
			var loader = new ExternalLightmapLoader(shaderDict, contentManager.ContentDir, logger);
			return loader.LoadLightmaps();
		}

		private TextureConverter CreateTextureConverter()
		{
			return options.noPak ?
				new TextureConverter(contentManager.ContentDir, options.outputDir, shaderDict, referencedTextures, logger, progress) :
				new TextureConverter(contentManager.ContentDir, sourceBsp, shaderDict, referencedTextures, logger, progress);
		}

		// Roughly how long each stage takes, measured converting Defrag maps, to divide the map's progress between the
		// stages by. Encoding the textures takes most of the time (see TextureConverter.EstimatedSeconds). Embedding the
		// sounds rewrites the pakfile the textures are already in, so it takes longer the more of them there are.
		private const float EntitySeconds = 0.1f;
		private const float SoundSecondsPerTextureSecond = 0.06f;
		private const float GeometrySeconds = 0.5f;
		private const float GeometrySecondsPerFace = 0.0001f;
		private const float LightmapSeconds = 0.3f;
		private const float LightGridSeconds = 1f;
		private const float VisibilitySeconds = 0.05f;
		// vvis on maps compiled without vis, unless --vis full makes it flow through a void the map is open to
		private const float VvisSecondsPerLeaf = 0.0005f;

		// Divides share of the map's progress between the stages after the materials, by how long they're estimated to
		// take from how long the textures are estimated to take and the map's faces
		private (float textures, float entities, float sounds, float geometry, float lightmaps, float lightGrid, float visibility) EstimateStageShares(float textures, float share)
		{
			var sounds = textures * SoundSecondsPerTextureSecond;
			var geometry = GeometrySeconds + quakeBsp.Faces.Count * GeometrySecondsPerFace;
			var visibility = GeneratesVisData ? quakeBsp.Leaves.Count * VvisSecondsPerLeaf : VisibilitySeconds;
			var total = textures + EntitySeconds + sounds + geometry + LightmapSeconds + LightGridSeconds + visibility;

			float Share(float seconds) => share * seconds / total;
			return (Share(textures), Share(EntitySeconds), Share(sounds), Share(geometry), Share(LightmapSeconds), Share(LightGridSeconds), Share(visibility));
		}

		private void ConvertEntities()
		{
			// Detect multiple skyboxes up front so the map spawns with the right one (worldspawn skyname) and
			// ConvertSkyboxSwappers can emit the swap triggers later, once the Source brushes/models exist.
			skyboxSwapPlan = new SkyboxSwapConverter(quakeBsp, ResolveSkyboxName, logger, GetSkyName()).Build();

			var converter = new EntityConverter(quakeBsp.Models, quakeBsp.Entities, sourceBsp.Entities, skyboxSwapPlan.DefaultSkyName!, options.minDamageToRespawnPlayer, options.ignoreZones, options.q3.offModeEntityFallback,
				new Q3PlayerCollision(quakeBsp), logger);
			converter.Convert();
		}

		// The Source skyname a sky surface maps to (worldspawn skyname / sv_skyname value), or null if the
		// texture isn't a real skybox. Mirrors GetSkyName's routing per texture: an image-box sky uses its
		// outerBox, a baked cloud sky uses its shader basename. Fake single-texture skies (IsSkySurface
		// false) and non-sky surfaces return null. Used by SkyboxSwapConverter to group sky faces by skybox.
		private string? ResolveSkyboxName(Texture texture)
		{
			if (!IsSkySurface(texture) || !shaderDict.TryGetValue(texture.Name, out var shader))
				return null;

			if (shader.skyParms != null && shader.skyParms.HasImageBox)
				return shader.skyParms.outerBox;

			if (CloudSkyboxBaker.IsCloudSkyShader(shader))
				return CloudSkyboxBaker.GetSkyName(texture.Name);

			return null;
		}

		// Source uses a single global skybox (skyname), but Q3 sky brushes directly reference a sky
		// shader. q3map2 bakes that shader name into each BSP texture entry, so resolve skyname from
		// the sky shader actually applied to brushes rather than from all parsed shaders.
		private string GetSkyName()
		{
			string cloudSkyName = null;
			foreach (var texture in quakeBsp.Textures)
			{
				if (!shaderDict.TryGetValue(texture.Name, out var shader))
					continue;

				// A real image skybox (skyParms <outerBox>) maps directly to Source's global skybox and takes
				// priority over a baked cloud sky.
				if (shader.skyParms != null && shader.skyParms.HasImageBox)
					return shader.skyParms.outerBox;

				// A dynamic cloud sky (skyParms, no box) is baked into a static skybox by CloudSkyboxBaker;
				// point skyname at those baked faces. Single-texture fake skies are converted as ordinary
				// surfaces instead (see IsSingleTextureSky).
				if (cloudSkyName == null && CloudSkyboxBaker.IsCloudSkyShader(shader))
					cloudSkyName = CloudSkyboxBaker.GetSkyName(texture.Name);
			}

			return cloudSkyName;
		}

		// A "fake sky" is a sky surface whose shader has no skyParms at all - it just draws a flat texture on
		// the brushes. Source supports only one global skybox, so we convert these as ordinary textured
		// surfaces (matching how Q3 renders them), which means they must NOT carry the Source sky flag.
		// Skies with skyParms are real skyboxes: an image box maps to skyname directly, and a dynamic cloud
		// sky (skyParms, no box) is baked into one by CloudSkyboxBaker - both keep the Source sky flag.
		private bool IsSingleTextureSky(string textureName)
		{
			return shaderDict.TryGetValue(textureName, out var shader) &&
				shader.skyParms == null &&
				shader.GetImageStages().Any();
		}

		// Decides whether a surface should reveal Source's single global skybox. q3map2 only bakes the
		// SURF_SKY flag into the BSP when the shader uses "surfaceparm sky", but a sky shader can render
		// purely from the "skyparms" keyword (the Q3 runtime marks it as sky from skyParms, no surfaceparm
		// needed). Those surfaces reach us without the BSP sky flag, so fall back to the shader: a real
		// image-box skybox or a baked cloud sky (the same skies GetSkyName resolves) must carry SURF_SKY,
		// or they render as ordinary - here untextured, white - world walls instead of the skybox.
		private bool IsSkySurface(Texture texture)
		{
			if (((Q3SurfaceFlags)texture.Flags).HasFlag(Q3SurfaceFlags.SURF_SKY))
				return !IsSingleTextureSky(texture.Name); // fake skies stay ordinary surfaces

			return shaderDict.TryGetValue(texture.Name, out var shader) &&
				((shader.skyParms != null && shader.skyParms.HasImageBox) ||
				CloudSkyboxBaker.IsCloudSkyShader(shader));
		}

		private void ConvertSounds()
		{
			// Sounds are looked up like the textures, the map's own among them
			var externalContent = new AssetSearchPath(searchPath.Folders.Select(folder => folder.Directory).ToArray());
			var converter = options.noPak ?
				new SoundConverter(contentManager.ContentDir, externalContent, options.outputDir, sourceBsp.Entities, logger) :
				new SoundConverter(contentManager.ContentDir, externalContent, sourceBsp, sourceBsp.Entities, logger);
			converter.Convert();
		}

		private void ConvertTextures()
		{
			foreach (var texture in quakeBsp.Textures)
				builder.AddTextureData(texture.Name);
		}

		private void ConvertPlanes()
		{
			// Copied index for index (no deduplication) since Q3 brush sides, nodes and leaves reference these planes
			foreach (var qPlane in quakeBsp.Planes)
				builder.AppendPlane(qPlane.Normal, qPlane.Distance);
		}

		// Note: This needs to be called after converting split faces in order to fix skyboxes not rendering
		private void ConvertNodes()
		{
			if (!options.oldBSP)
				builder.SetLumpVersion(Node.GetIndexForLump(sourceBsp.MapType), 1);

			foreach (var qNode in quakeBsp.Nodes)
			{
				var data = new byte[Node.GetStructLength(sourceBsp.MapType)];
				var node = new Node(data, sourceBsp.Nodes);

				node.PlaneIndex = qNode.PlaneIndex;
				node.Child1Index = qNode.Child1Index;
				node.Child2Index = qNode.Child2Index;
				node.Minimums = qNode.Minimums;
				node.Maximums = qNode.Maximums;

				// Note: On Source BSP's, these values are used to specify which faces are used to split the node (the face will have the "onNode" flag set to true)
				node.FirstFaceIndex = 0;
				node.NumFaceIndices = 0;

				node.AreaIndex = 0; // TODO: Figure out how to compute areas

				sourceBsp.Nodes.Add(node);
			}

			UpdateSplitFaces();
		}

		// Assigns face ids to nodes by searching for the face that was used to split the node into its children
		// This is necessary to get skyboxes to render correctly (and perhaps some other engine optimizations)
		private void UpdateSplitFaces()
		{
			// TODO: Does this need to be done for all model head nodes?
			var rootNode = sourceBsp.Nodes[0];

			UpdateSplitFacesRecursive(rootNode.Child1);
			UpdateSplitFacesRecursive(rootNode.Child2);
		}

		private IEnumerable<int> UpdateSplitFacesRecursive(ILumpObject obj)
		{
			if (obj is Leaf)
				return ((Leaf)obj).MarkFaces;

			var node = (Node)obj;
			var faces = UpdateSplitFacesRecursive(node.Child1).Concat(
				UpdateSplitFacesRecursive(node.Child2));

			// Find the face that splits this node
			var vertices = sourceBsp.PrimitiveVertices;
			foreach (var faceIndex in faces)
			{
				var face = sourceBsp.Faces[faceIndex];

				var surfaceFlags = (SourceSurfaceFlags)face.TextureInfo.Flags;
				if (!surfaceFlags.HasFlag(SourceSurfaceFlags.SURF_SKY))
					continue;

				var primitive = sourceBsp.Primitives[face.FirstPrimitive];
				var plane = Plane.CreateFromVertices(
					vertices[primitive.FirstVertex],
					vertices[primitive.FirstVertex + 1],
					vertices[primitive.FirstVertex + 2]);

				// TODO: Should this check be more precise?
				// Splitting face will be in between each child node
				if (IsPlaneCoplanarWithNode(plane, node.Child1) && IsPlaneCoplanarWithNode(plane, node.Child2) &&
					IsPlaneBetweenNodes(plane, node.Child1, node.Child2))
				{
					node.FirstFaceIndex = faceIndex;
					node.NumFaceIndices = 1;

					break;
				}
			}

			return faces;
		}

		private bool IsPlaneCoplanarWithNode(Plane plane, ILumpObject node)
		{
			(var mins, var maxs) = GetMinsMaxs(node);
			return plane.HasPoint(mins) || plane.HasPoint(maxs);
		}

		private bool IsPlaneBetweenNodes(Plane plane, ILumpObject node1, ILumpObject node2)
		{
			(var mins1, var maxs1) = GetMinsMaxs(node1);
			(var mins2, var maxs2) = GetMinsMaxs(node2);
			var center1 = (mins1 + maxs1) / 2;
			var center2 = (mins2 + maxs2) / 2;

			return plane.GetSide(center1) != plane.GetSide(center2);
		}

		private (Vector3, Vector3) GetMinsMaxs(ILumpObject obj)
		{
			if (obj is Node)
			{
				var node = (Node)obj;
				return (node.Minimums, node.Maximums);
			}
			else
			{
				var leaf = (Leaf)obj;
				return (leaf.Minimums, leaf.Maximums);
			}
		}

		private void ConvertLeaves()
		{
			var version = options.oldBSP ? 1 : 2;
			builder.SetLumpVersion(Leaf.GetIndexForLump(sourceBsp.MapType), version);

			foreach (var qLeaf in quakeBsp.Leaves)
			{
				var data = new byte[Leaf.GetStructLength(sourceBsp.MapType)];
				var leaf = new Leaf(data, sourceBsp.Leaves);

				if (sourceBsp.Leaves.Count == 0)
				{
					leaf.Contents = (int)SourceContentsFlags.CONTENTS_SOLID; // First leaf is always solid, otherwise game crashes
					leaf.Flags = 0;
				}
				else
				{
					leaf.Contents = qLeaf.Area >= 0 ? 0 : 1; // Set to 0 when inside map, 1 when outside map or overlapping brush
					leaf.Flags = qLeaf.Area >= 0 ? (int)(LeafFlags.RADIAL | LeafFlags.SKY2D) : 0; // TODO: Detect if the leaf has a leaf face that has a texinfo with the SURF_SKY or SURF_SKY2D flag
				}
				leaf.Visibility = qLeaf.Visibility;
				leaf.Area = 0; // TODO: Convert Q3 areas?
				leaf.Minimums = qLeaf.Minimums;
				leaf.Maximums = qLeaf.Maximums;
				leaf.FirstMarkFaceIndex = qLeaf.FirstMarkFaceIndex;
				leaf.NumMarkFaceIndices = qLeaf.NumMarkFaceIndices;
				leaf.FirstMarkBrushIndex = qLeaf.FirstMarkBrushIndex;
				leaf.NumMarkBrushIndices = qLeaf.NumMarkBrushIndices;
				leaf.LeafWaterDataID = -1;

				sourceBsp.Leaves.Add(leaf);
			}
		}

		private void ConvertLeaves_SplitFaces()
		{
			var version = options.oldBSP ? 1 : 2;
			builder.SetLumpVersion(Leaf.GetIndexForLump(sourceBsp.MapType), version);

			var currentFaceIndex = 0;

			foreach (var qLeaf in quakeBsp.Leaves)
			{
				var data = new byte[Leaf.GetStructLength(sourceBsp.MapType)];
				var leaf = new Leaf(data, sourceBsp.Leaves);

				if (sourceBsp.Leaves.Count == 0)
				{
					leaf.Contents = (int)SourceContentsFlags.CONTENTS_SOLID; // First leaf is always solid, otherwise game crashes
					leaf.Flags = 0;
				}
				else
				{
					leaf.Contents = qLeaf.Area >= 0 ? 0 : 1; // Set to 0 when inside map, 1 when outside map or overlapping brush
					leaf.Flags = qLeaf.Area >= 0 ? (int)(LeafFlags.RADIAL | LeafFlags.SKY2D) : 0; // TODO: Detect if the leaf has a leaf face that has a texinfo with the SURF_SKY or SURF_SKY2D flag
				}
				leaf.Visibility = qLeaf.Visibility;
				leaf.Area = 0; // TODO: Convert Q3 areas?
				leaf.Minimums = qLeaf.Minimums;
				leaf.Maximums = qLeaf.Maximums;

				leaf.FirstMarkFaceIndex = currentFaceIndex;
				var numFaces = 0;
				for (var i = 0; i < qLeaf.NumMarkFaceIndices; i++)
				{
					// Unsupported face types (e.g. Billboard) are never added to splitFaceDict during face
					// conversion, so a leaf that marks one has no split faces for it. Treat it as zero faces
					// instead of throwing on the lookup (matches ConvertLeafFaces_SplitFaces below).
					if (splitFaceDict.TryGetValue((int)quakeBsp.LeafFaces[qLeaf.FirstMarkFaceIndex + i], out var splitFaces))
						numFaces += splitFaces.Length;
				}
				leaf.NumMarkFaceIndices = numFaces;
				currentFaceIndex += numFaces;

				leaf.FirstMarkBrushIndex = qLeaf.FirstMarkBrushIndex;
				leaf.NumMarkBrushIndices = qLeaf.NumMarkBrushIndices;
				leaf.LeafWaterDataID = -1;

				sourceBsp.Leaves.Add(leaf);
			}
		}

		private void ConvertLeafFaces()
		{
			if (!options.oldBSP)
				builder.SetLumpVersion(NumList.GetIndexForLeafFacesLump(sourceBsp.MapType, out _), 1);

			foreach (var qLeafFace in quakeBsp.LeafFaces)
				sourceBsp.LeafFaces.Add(qLeafFace);
		}

		private void ConvertLeafFaces_SplitFaces()
		{
			if (!options.oldBSP)
				builder.SetLumpVersion(NumList.GetIndexForLeafFacesLump(sourceBsp.MapType, out _), 1);

			foreach (var qLeafFace in quakeBsp.LeafFaces)
			{
				// Unsupported face types (e.g. Billboard) have no splitFaceDict entry; skip them so we emit the
				// same leaf face count that ConvertLeaves_SplitFaces sized the leaves for (and don't throw here).
				if (!splitFaceDict.TryGetValue((int)qLeafFace, out var splitFaceIndices))
					continue;

				for (var i = 0; i < splitFaceIndices.Length; i++)
					sourceBsp.LeafFaces.Add(splitFaceIndices[i]);
			}
		}

		private void ConvertLeafBrushes()
		{
			if (!options.oldBSP)
				builder.SetLumpVersion(NumList.GetIndexForLeafBrushesLump(sourceBsp.MapType, out _), 1);

			foreach (var qLeafBrush in quakeBsp.LeafBrushes)
				sourceBsp.LeafBrushes.Add(qLeafBrush);
		}

		private void ConvertModels()
		{
			var exceededMaxExtents = false;

			for (var i = 0; i < quakeBsp.Models.Count; i++)
			{
				var qModel = quakeBsp.Models[i];

				var data = new byte[Model.GetStructLength(sourceBsp.MapType)];
				var sModel = new Model(data, sourceBsp.Models);

				var mins = qModel.Minimums;
				var maxs = qModel.Maximums;
				var minExtents = options.oldBSP ? -16384 : -65536;
				var maxExtents = options.oldBSP ? 16384 : 65536;
				//sModel.Minimums = new Vector3(Math.Clamp(mins.X(), minExtents, maxExtents), Math.Clamp(mins.Y(), minExtents, maxExtents), Math.Clamp(mins.Z(), minExtents, maxExtents));
				//sModel.Maximums = new Vector3(Math.Clamp(maxs.X(), minExtents, maxExtents), Math.Clamp(maxs.Y(), minExtents, maxExtents), Math.Clamp(maxs.Z(), minExtents, maxExtents));

				if (mins.X() < minExtents || mins.Y() < minExtents || mins.Z() < minExtents ||
					maxs.X() > maxExtents || maxs.Y() > maxExtents || maxs.Z() > maxExtents)
				{
					exceededMaxExtents = true;
					logger.Log($"Warning: Brush model *{i} is outside Source's maximum extents of ±{maxExtents} units ({mins} to {maxs})");
				}

				// TODO: Re-center mins/maxs and set trigger entity origin?
				sModel.Minimums = mins;
				sModel.Maximums = maxs;
				sModel.Origin = new Vector3(0f, 0f, 0f);
				if (qModel.FirstFaceIndex < splitFaceDict.Count)
				{
					// Conversion expands or drops faces (patches split into sub-patches, each emitting a visible
					// primitive face plus a collision face; meshes triangulated; fog faces dropped to nodraw), so
					// the Source face count differs from the Quake model's. Walk the model's face range to find the
					// first emitted Source face and sum the expanded counts, skipping faces that emitted nothing (a
					// dropped face has an empty split, so indexing [0] would throw); otherwise per-model surface
					// passes in the engine (e.g. Mod_ComputeBrushModelFlags) skip faces or index a dropped range.
					var firstFace = -1;
					var numFaces = 0;
					for (var f = 0; f < qModel.NumFaces; f++)
					{
						if (splitFaceDict.TryGetValue(qModel.FirstFaceIndex + f, out var splitFaces) && splitFaces.Length > 0)
						{
							if (firstFace < 0)
								firstFace = splitFaces[0];
							numFaces += splitFaces.Length;
						}
					}
					sModel.FirstFaceIndex = firstFace < 0 ? 0 : firstFace;
					sModel.NumFaces = numFaces;
				}
				else
				{
					sModel.FirstFaceIndex = qModel.FirstFaceIndex;
					sModel.NumFaces = qModel.NumFaces;
				}

				if (i == 0)
					sModel.HeadNodeIndex = 0;
				else if (TryCreateHeadNode(qModel.FirstBrushIndex, out var nodeIndex))
					sModel.HeadNodeIndex = nodeIndex;
				else
				{
					// Patch-only models have no brush in a leaf; skipping one would shift every later "*N" model reference
					var firstLeafBrush = sourceBsp.LeafBrushes.Count;
					for (var b = 0; b < qModel.NumBrushes; b++)
						sourceBsp.LeafBrushes.Add(qModel.FirstBrushIndex + b);

					sModel.HeadNodeIndex = builder.AddOrphanHeadNode(firstLeafBrush, qModel.NumBrushes, mins, maxs);
					var node = sourceBsp.Nodes[sModel.HeadNodeIndex];
					node.FirstFaceIndex = sModel.FirstFaceIndex;
					node.NumFaceIndices = sModel.NumFaces;
				}

				// Q3 brushes are converted 1:1 (see ConvertBrushes), so the model's brush range carries over as is
				builder.SetModelBrushes(sourceBsp.Models.Count, Enumerable.Range(qModel.FirstBrushIndex, qModel.NumBrushes).ToArray());
				sourceBsp.Models.Add(sModel);
			}

			if (exceededMaxExtents)
				throw new Exception($"{quakeBsp.MapName} is bigger than Source's maximum extents of ±{(options.oldBSP ? 16384 : 65536)} units");
		}

		private void ConvertFuncDoorTriggers()
		{
			var doorEntities = sourceBsp.Entities
				.Where(e => e.ClassName == "func_door")
				.ToList();

			foreach (var door in doorEntities)
			{
				var modelNumber = door.ModelNumber;
				if (modelNumber <= 0 || modelNumber >= sourceBsp.Models.Count)
					continue;

				if (!string.IsNullOrEmpty(door["targetname"]) || (float.TryParse(door["health"], out var health) && health > 0)) // create trigger only if it isn't being targeted or can't be shot open
					continue;

				var model = sourceBsp.Models[modelNumber];
				var mins = model.Minimums;
				var maxs = model.Maximums;

				ExpandDoorTriggerBounds(ref mins, ref maxs);

				door.Name = $"door{modelNumber}";

				var triggerModelIndex = builder.AddBoxTriggerModel(mins, maxs);

				var trigger = new Entity();
				trigger.ClassName = "trigger_multiple";
				trigger["model"] = $"*{triggerModelIndex}";
				trigger["wait"] = "0";
				trigger["spawnflags"] = "1";
				trigger.connections.Add(new Entity.EntityConnection()
				{
					name = "OnStartTouch",
					target = door["targetname"],
					action = "Open",
					param = null,
					delay = 0,
					fireOnce = -1
				});
				sourceBsp.Entities.Add(trigger);
			}
		}

		// Emits the multi-skybox swap setup detected in ConvertEntities. Source has a single global 2D skybox
		// (sv_skyname); the map spawns with skyboxSwapPlan.DefaultSkyName (set on worldspawn) and each region
		// gets a skybox_swapper point entity plus a trigger_multiple covering that skybox's visibility volume.
		// Entering the trigger fires the swapper, which sets sv_skyname to that skybox. Regions are non-co-visible
		// (SkyboxSwapConverter guarantees it) so only one skybox is ever needed at a time. No-op for single-sky maps.
		private void ConvertSkyboxSwappers()
		{
			if (skyboxSwapPlan == null || skyboxSwapPlan.Regions.Count == 0)
				return;

			for (var i = 0; i < skyboxSwapPlan.Regions.Count; i++)
			{
				var region = skyboxSwapPlan.Regions[i];
				if (region.Boxes.Count == 0)
					continue;

				var swapperName = $"_skybox_swap_{i}";

				var swapper = new Entity();
				swapper.ClassName = "skybox_swapper";
				swapper["targetname"] = swapperName;
				swapper["SkyboxName"] = region.SkyName;
				// skybox_swapper is a point entity; place it at the first box center (position is irrelevant).
				swapper.Origin = (region.Boxes[0].mins + region.Boxes[0].maxs) * 0.5f;
				sourceBsp.Entities.Add(swapper);

				var triggerModelIndex = builder.AddBoxTriggerModel(region.Boxes);

				var trigger = new Entity();
				trigger.ClassName = "trigger_multiple";
				trigger["model"] = $"*{triggerModelIndex}";
				trigger["spawnflags"] = "1"; // SF_TRIGGER_ALLOW_CLIENTS
				trigger["wait"] = "0";
				trigger.connections.Add(new Entity.EntityConnection()
				{
					name = "OnStartTouch",
					target = swapperName,
					action = "Trigger",
					param = null,
					delay = 0,
					fireOnce = -1
				});
				sourceBsp.Entities.Add(trigger);
			}
		}

		// Replicates Q3's Think_SpawnNewDoorTrigger bounds expansion: find the thinnest axis and expand it by 120 units each direction
		private static void ExpandDoorTriggerBounds(ref Vector3 mins, ref Vector3 maxs)
		{
			var extentX = maxs.X() - mins.X();
			var extentY = maxs.Y() - mins.Y();
			var extentZ = maxs.Z() - mins.Z();

			int best = 0;
			var minExtent = extentX;
			if (extentY < minExtent) { minExtent = extentY; best = 1; }
			if (extentZ < minExtent) { best = 2; }

			if (best == 0)
			{
				mins = new Vector3(mins.X() - 120, mins.Y(), mins.Z());
				maxs = new Vector3(maxs.X() + 120, maxs.Y(), maxs.Z());
			}
			else if (best == 1)
			{
				mins = new Vector3(mins.X(), mins.Y() - 120, mins.Z());
				maxs = new Vector3(maxs.X(), maxs.Y() + 120, maxs.Z());
			}
			else
			{
				mins = new Vector3(mins.X(), mins.Y(), mins.Z() - 120);
				maxs = new Vector3(maxs.X(), maxs.Y(), maxs.Z() + 120);
			}
		}

		// depthForOpaque (Q3 distance at which the fog becomes fully opaque) that maps to a volumetric
		// density of 1.0. Thicker fog (smaller depth) -> higher density. Source's density slider runs
		// 0..1.5, so this is a heuristic mapping that may need per-map tuning.
		private const float FogDensityReference = 512f;

		// Replaces each Quake 3 fog brush with an obb_volumefog point entity placed at the brush's center,
		// sized to its axis-aligned bounds. Q3 fog is an absorption model (flat color + opaque
		// distance); Strata's is a scattering volumetric, so the color maps to emissive_color and the opaque
		// distance is converted to an approximate density.
		private void ConvertObbFog()
		{
			// Quake brushes map 1:1 onto the leading source brushes (same index, shared brush side range).
			var brushCount = Math.Min(quakeBsp.Brushes.Count, sourceBsp.Brushes.Count);
			for (var i = 0; i < brushCount; i++)
			{
				if (!IsFogBrush(quakeBsp.Brushes[i], out var fogParms))
					continue;

				var fogBrush = sourceBsp.Brushes[i];
				if (!builder.TryComputeBrushBounds(fogBrush.FirstSideIndex, fogBrush.NumSides, out var mins, out var maxs))
					continue;

				// Expand thin fog layers downward to a minimum height (lower the bottom, keep the original top
				// in place) so the volume spans enough view froxels to avoid flickering as the camera pans.
				if (maxs.Z() - mins.Z() < options.q3.fogMinHeight)
					mins = new Vector3(mins.X(), mins.Y(), maxs.Z() - options.q3.fogMinHeight);

				var center = (mins + maxs) * 0.5f;
				var size = maxs - mins;

				var color = fogParms.color;
				var density = Math.Clamp(FogDensityReference / Math.Max(fogParms.depthForOpaque, 1f), 0.01f, 1.5f);

				var fog = new Entity();
				fog.ClassName = "obb_volumefog";
				fog.Origin = center;
				// obb_volumefog stores full (not half) extents as width=X, depth=Y, height=Z (see COBBVolumeFog::Spawn)
				fog["width"] = FormatFloat(size.X());
				fog["depth"] = FormatFloat(size.Y());
				fog["height"] = FormatFloat(size.Z());
				fog["density"] = FormatFloat(density);
				// Q3 fog is a flat, light-independent color. The volumetric's scattering term only shows color
				// where the volume is lit, which converted Q3 maps usually aren't (no sky/dynamic light feeds the
				// volumetric), so scattering alone renders black. Map the color to emissive_color instead so it's
				// always visible, matching Q3's constant-color fog. KeyValue parses "R G B A" as 0-255; alpha
				// scales the color's contribution.
				fog["emissive_color"] = $"{FormatFloat(color.X() * 255f)} {FormatFloat(color.Y() * 255f)} {FormatFloat(color.Z() * 255f)} 255";
				sourceBsp.Entities.Add(fog);
			}
		}

		// A Quake 3 brush is a fog brush when its shader declares fogParms (matches IsFogFace).
		private bool IsFogBrush(Brush qBrush, out Shader.FogParms fogParms)
		{
			fogParms = null;
			if (string.IsNullOrEmpty(qBrush.Texture.Name))
				return false;

			if (shaderDict.TryGetValue(qBrush.Texture.Name, out var shader) && shader.fogParms != null)
			{
				fogParms = shader.fogParms;
				return true;
			}

			return false;
		}

		// Formats a float for an entity keyvalue using invariant culture so locales using ',' as the
		// decimal separator don't produce values the engine can't parse.
		private static string FormatFloat(float value)
		{
			return value.ToString(CultureInfo.InvariantCulture);
		}

		// Duplicates each Quake 3 lava brush (CONTENTS_LAVA) into a trigger_hurt brush entity that kills the
		// player on contact. The original lava brush is left intact; this adds a parallel trigger volume.
		private void ConvertLavaTriggers()
		{
			// Quake brushes map 1:1 onto the leading source brushes (same index, shared brush side range);
			// any brushes appended later (e.g. func_door box triggers) sit past quakeBsp.Brushes.Count.
			var brushCount = Math.Min(quakeBsp.Brushes.Count, sourceBsp.Brushes.Count);
			for (var i = 0; i < brushCount; i++)
			{
				var q3Contents = (Q3ContentsFlags)quakeBsp.Brushes[i].Texture.Contents;
				if (!q3Contents.HasFlag(Q3ContentsFlags.CONTENTS_LAVA))
					continue;

				var lavaBrush = sourceBsp.Brushes[i];
				if (!builder.TryComputeBrushBounds(lavaBrush.FirstSideIndex, lavaBrush.NumSides, out var mins, out var maxs))
					continue;

				var triggerModelIndex = CreateLavaTriggerModel(lavaBrush, mins, maxs);

				var trigger = new Entity();
				trigger.ClassName = "trigger_hurt";
				trigger["model"] = $"*{triggerModelIndex}";
				trigger["damage"] = "200"; // Enough to kill/respawn the player on contact
				trigger["spawnflags"] = "1"; // SF_TRIGGER_ALLOW_CLIENTS
				sourceBsp.Entities.Add(trigger);
			}
		}

		// Duplicates a lava brush's geometry into a new brush (with its own side range) flagged CONTENTS_SOLID
		// so the engine's trigger touch trace registers, then wraps it in a brush model.
		private int CreateLavaTriggerModel(Brush lavaBrush, Vector3 mins, Vector3 maxs)
		{
			var brushSideStart = sourceBsp.BrushSides.Count;
			for (var i = 0; i < lavaBrush.NumSides; i++)
			{
				var src = sourceBsp.BrushSides[lavaBrush.FirstSideIndex + i];
				builder.AddBrushSide(src.PlaneIndex, src.TextureIndex);
			}

			// CONTENTS_SOLID (a MASK_SOLID bit) is required for the trigger touch trace to hit the brush
			var brushIndex = builder.AddBrush(brushSideStart, lavaBrush.NumSides, (int)SourceContentsFlags.CONTENTS_SOLID);

			return builder.AddBrushModel(brushIndex, mins, maxs);
		}

		// TODO: Add face references in order for showtriggers_toggle to work?
		// Creates a head node using the leaf that references the brush index (seems to be required to get trigger collisions working)
		private bool TryCreateHeadNode(int brushIndex, out int nodeIndex)
		{
			var leafIndex = FindLeafIndex(brushIndex);
			if (leafIndex < 0)
			{
				nodeIndex = -1;
				return false;
			}

			var data = new byte[Node.GetStructLength(sourceBsp.MapType)];
			var node = new Node(data, sourceBsp.Nodes);

			node.Child1Index = -leafIndex - 1;
			node.Child2Index = -leafIndex - 1;

			// Note: This fixes translucent brush entities not rendering
			var leaf = sourceBsp.Leaves[leafIndex];
			if (leaf.NumMarkFaceIndices > 0)
			{
				// For some reason the faces are in reverse order
				node.FirstFaceIndex = (int)sourceBsp.LeafFaces[leaf.FirstMarkFaceIndex] - (leaf.NumMarkFaceIndices - 1);
				node.NumFaceIndices = leaf.NumMarkFaceIndices;
			}

			sourceBsp.Nodes.Add(node);

			nodeIndex = sourceBsp.Nodes.Count - 1;
			return true;
		}

		// Finds a leaf that references the brush index
		private int FindLeafIndex(int brushIndex)
		{
			var leafBrushes = sourceBsp.LeafBrushes;

			for (var i = 0; i < sourceBsp.Leaves.Count; i++)
			{
				var leaf = sourceBsp.Leaves[i];
				for (var j = 0; j < leaf.NumMarkBrushIndices; j++)
				{
					if (leafBrushes[leaf.FirstMarkBrushIndex + j] == brushIndex)
						return i;
				}
			}

			return -1;
		}

		private void ConvertBrushes()
		{
			foreach (var qBrush in quakeBsp.Brushes)
			{
				var contents = GetBrushContents(qBrush.Texture);

				// Tag fog brushes as CONTENTS_FOG (non-solid) so the engine picks them up as bounds-based fog
				// volumes (the %compileFog equivalent). The Fog surface still renders the outside view.
				if (IsFogBrush(qBrush, out _))
				{
					contents &= ~(int)SourceContentsFlags.CONTENTS_SOLID;
					contents |= (int)SourceContentsFlags.CONTENTS_FOG;

					// Point every side at the brush's fog texture. The engine reads a fog volume's appearance
					// ($fogcolor / $fogdepthforopaque) off the material of one of the brush's sides
					// (see the engine's LoadFogVolumes), but a Q3 fog brush defines the fog at the brush level -
					// R_LoadFogs takes the shader from the FOGS lump by brushNum, independent of the side textures -
					// so its sides can be noshader/caulk. Overriding all sides to the fog material (the sides are
					// nodraw, so this has no visual effect) guarantees the engine always finds the fog appearance.
					for (var j = 0; j < qBrush.NumSides; j++)
						fogBrushSideTexture[qBrush.FirstSideIndex + j] = qBrush.Texture;
				}

				builder.AddBrush(qBrush.FirstSideIndex, qBrush.NumSides, contents);
			}
		}

		private int GetBrushContents(Texture texture)
		{
			// TODO: Handle other texture contents flags
			var sourceContents = SourceContentsFlags.CONTENTS_EMPTY;
			var q3Contents = (Q3ContentsFlags)texture.Contents;

			if (q3Contents.HasFlag(Q3ContentsFlags.CONTENTS_SOLID))
				sourceContents |= SourceContentsFlags.CONTENTS_SOLID;

			if (q3Contents.HasFlag(Q3ContentsFlags.CONTENTS_LAVA) ||
				q3Contents.HasFlag(Q3ContentsFlags.CONTENTS_WATER))
			{
				sourceContents |= SourceContentsFlags.CONTENTS_WATER;
			}

			if (q3Contents.HasFlag(Q3ContentsFlags.CONTENTS_SLIME))
				sourceContents |= SourceContentsFlags.CONTENTS_SLIME;

			if (q3Contents.HasFlag(Q3ContentsFlags.CONTENTS_PLAYERCLIP))
				sourceContents |= SourceContentsFlags.CONTENTS_PLAYERCLIP;

			if (q3Contents.HasFlag(Q3ContentsFlags.CONTENTS_TRANSLUCENT))
				sourceContents |= SourceContentsFlags.CONTENTS_TRANSLUCENT;

			return (int)sourceContents;
		}

		private void ConvertBrushSides()
		{
			if (!options.oldBSP)
				builder.SetLumpVersion(BrushSide.GetIndexForLump(sourceBsp.MapType), 1);

			for (var i = 0; i < quakeBsp.BrushSides.Count; i++)
			{
				var qBrushSide = quakeBsp.BrushSides[i];

				// Fog brush sides all use the brush's fog texture so the engine reads $fogcolor off whichever side
				// it picks (see ConvertBrushes); every other side keeps its own texture.
				var texture = fogBrushSideTexture.TryGetValue(i, out var fogTexture) ? fogTexture : qBrushSide.Texture;

				// q3map2 writes the bevel sides it adds to brushes (AddBrushBevels) without a shader, and the BSP has
				// no other bevel flag. Flagging them like vbsp does lets the engine (and zone generation) tell them apart.
				var isBevel = qBrushSide.Texture.Name == "noshader";

				builder.AddBrushSide(qBrushSide.PlaneIndex, GetBrushSideTextureInfoIndex(qBrushSide, texture), isBevel);
			}
		}

		// Lookup texture info index using the given texture's name. If it doesn't exist, create a new texture info
		// (using the brush side's plane for the UV axes).
		private int GetBrushSideTextureInfoIndex(BrushSide qBrushSide, Texture texture)
		{
			var textureIndex = builder.LookupTextureInfo(texture.Name);
			if (textureIndex > -1)
				return textureIndex;

			(var uAxis, var vAxis) = GetTextureVectorsWithNormal(qBrushSide.Plane.Normal);
			return CreateTextureInfo(texture, uAxis, vAxis);
		}

		// q3map2 lights some surfaces by their vertex colors instead of a lightmap, which Source world surfaces can't draw,
		// so they get lightmaps baked from the colors
		private void BakeVertexLitLightmaps()
		{
			for (var faceIndex = 0; faceIndex < quakeBsp.Faces.Count; faceIndex++)
			{
				var qFace = quakeBsp.Faces[faceIndex];
				if (!TryGetVertexLight(qFace, out var vertexLight))
					continue;

				var colors = qFace.Vertices.Select(x => GetVertexColor(x.color)).ToArray();
				var brightness = options.q3.brightness;
				Vector3 ToLinear(Vector3 color) => new Vector3(
					brightness.LightToLinear(color.X * vertexLight),
					brightness.LightToLinear(color.Y * vertexLight),
					brightness.LightToLinear(color.Z * vertexLight));

				vertexLitLightmaps[faceIndex] = qFace.Type == FaceType.Patch ?
					VertexLitLightmapBaker.BakePatch(qFace.Vertices.Select(x => x.position).ToArray(), colors,
						(int)qFace.PatchSize.X, (int)qFace.PatchSize.Y, VERTEX_LIT_LUXEL_SIZE * options.scale, ToLinear) :
					VertexLitLightmapBaker.BakeTriangles(colors, qFace.Indices.ToArray(), ToLinear);
			}

			if (vertexLitLightmaps.Count > 0)
				logger.Log($"Baked lightmaps from the vertex colors of {vertexLitLightmaps.Count} faces");
		}

		// Whether Quake 3 lights the face with its vertex colors, and how brightly (1 for rgbGen exactVertex, which draws
		// them like lightmaps)
		private bool TryGetVertexLight(Face qFace, out float vertexLight)
		{
			vertexLight = 1f;
			if (qFace.Lightmap >= 0 || qFace.NumVertices == 0 || qFace.Type is not (FaceType.Polygon or FaceType.Mesh or FaceType.Patch))
				return false;

			var texture = qFace.Texture;
			var flags = (Q3SurfaceFlags)texture.Flags;
			if ((flags & (Q3SurfaceFlags.SURF_NODRAW | Q3SurfaceFlags.SURF_SKY)) != 0)
				return false;

			// Quake 3 draws a texture with no shader exactVertex on surfaces lit by vertex. Only a shader gives nolightmap,
			// so one that has it is missing. Tool textures were renamed (ReplaceToolTextures).
			if (!shaderDict.TryGetValue(texture.Name, out var shader))
				return !flags.HasFlag(Q3SurfaceFlags.SURF_NOLIGHTMAP) && !texture.Name.StartsWith("tools/", StringComparison.OrdinalIgnoreCase);

			var stage = shader.GetVertexColorStage();
			if (stage == null || shader.fogParms != null || HasExternalLightmap(shader))
				return false;

			if (stage.rgbGen == ColorGen.CGEN_VERTEX)
				vertexLight = options.q3.brightness.IdentityLight;

			return true;
		}

		// A vertex color as Quake 3 loads it (0-255)
		private Vector3 GetVertexColor(System.Drawing.Color color)
		{
			var (r, g, b) = (color.R, color.G, color.B);
			if (options.q3.clampOverbright)
				(r, g, b) = ColorUtil.ApplyOverbrightClamp(r, g, b, (int)options.q3.brightness.OverbrightCeiling);

			return new Vector3(r, g, b);
		}

		private static bool HasExternalLightmap(Shader shader)
		{
			return shader.stages.Any(x => x.bundles[0].tcGen == TexCoordGen.TCGEN_LIGHTMAP && x.bundles[0].images[0] != "$lightmap");
		}

		private void ConvertFaces()
		{
			if (!options.oldBSP)
			{
				builder.SetLumpVersion(Face.GetIndexForLump(sourceBsp.MapType), 2);
				builder.SetLumpVersion(Displacement.GetIndexForLump(sourceBsp.MapType), 1);
				builder.SetLumpVersion(Edge.GetIndexForLump(sourceBsp.MapType), 1);
				builder.SetLumpVersion(NumList.GetIndexForIndicesLump(sourceBsp.MapType, out _), 1);
				builder.SetLumpVersion(Primitive.GetIndexForLump(sourceBsp.MapType), 1);
				builder.SetLumpVersion(NumList.GetIndexForPrimitiveIndicesLump(sourceBsp.MapType, out _), 1);

				builder.AddPrimitiveTextureInfoGameLump();
			}
			else
				builder.SetLumpVersion(Face.GetIndexForLump(sourceBsp.MapType), 1);

			// Map needs at least one surface edge to load
			//CreateEdge(default, default, 0);

			var unsupportedFaces = new Dictionary<FaceType, int>();
			for (var faceIndex = 0; faceIndex < quakeBsp.Faces.Count; faceIndex++)
			{
				// TODO: Handle different face types
				var qFace = quakeBsp.Faces[faceIndex];

				sourceBsp.Normals.Add(qFace.Normal);

				switch (qFace.Type)
				{
					case FaceType.Polygon:
					case FaceType.Mesh: // Used for Q3 models
						ConvertPolygon(faceIndex);
						break;
					case FaceType.Patch:
						ConvertPatch(faceIndex);
						break;
					case FaceType.Billboard:
					default:
						unsupportedFaces[qFace.Type] = unsupportedFaces.GetValueOrDefault(qFace.Type) + 1;
						break;
				}
			}

			foreach (var (type, count) in unsupportedFaces)
				logger.Log($"Warning: {count} {type.ToString().ToLowerInvariant()} faces aren't supported, so they aren't converted");
		}

		private void ConvertPolygon(int faceIndex)
		{
			var qFace = quakeBsp.Faces[faceIndex];

			if (IsFogFace(qFace))
			{
				// A fog shader that also carries visible stages (e.g. the scrolling clouds on textures/sfx/hellfog)
				// draws those over the fog boundary in Q3. Reproduce that as a one-sided overlay surface; the fog
				// volume itself is still the CONTENTS_FOG brush + Fog overlay. Skipped in obb fog mode (no overlay
				// material is generated there) and when disabled via options.q3.noFogOverlay.
				if (!options.q3.useObbFog && !options.q3.noFogOverlay && TryCreateFogOverlayFace(faceIndex))
					return;

				// Otherwise fog brush faces are not drawn. The engine tracks the brush as a bounds-based fog volume
				// (CONTENTS_FOG) and composites a depth-clipped fog overlay for it, giving a single unified fog
				// that reads correctly from inside or outside the volume. A drawn translucent face would fog
				// everything behind it and double up with the overlay. The brush stays tagged CONTENTS_FOG and its
				// brush sides keep the fog material, so the engine still reads the fog appearance ($fogcolor /
				// $fogdepthforopaque). (obb fog mode also drops the face, building froxel volume
				// entities instead.)
				splitFaceDict[faceIndex] = Array.Empty<int>();
				return;
			}

			// TODO: Re-use brush planes?
			var planeIndex = CreatePlane(qFace); // Quake faces don't have planes, so create one

			// Non-planar triangle soups have a zero normal, which passes every engine decal plane test
			var hasPlane = qFace.Normal != Vector3.Zero;
			var textureInfoIndex = CreateTextureInfo(qFace, qFace.FirstIndexIndex,
				extraFlags: hasPlane ? 0 : (int)SourceSurfaceFlags.SURF_NODECALS);

			var vertices = qFace.Vertices.ToArray();
			var indices = qFace.Indices.ToArray();
			var hullVerts = HullConverter.ConvertConvexHull(vertices, qFace.Normal);
			if (vertexLitLightmaps.TryGetValue(faceIndex, out var vertexLitLightmap))
				(vertices, indices) = SplitTriangleVertices(vertices, indices, vertexLitLightmap);

			var pieces = new List<int[]> { Enumerable.Range(0, hullVerts.Count).ToArray() };
			var pieceIndices = new[] { indices };
			if (hasPlane && hullVerts.Count > MAX_FACE_EDGES)
			{
				var splitPieces = SplitConvexHull(hullVerts.Count);
				var splitIndices = AssignTrianglesToPieces(vertices, indices, hullVerts, splitPieces, qFace.Normal);
				if (splitIndices.All(x => x.Length > 0))
				{
					pieces = splitPieces;
					pieceIndices = splitIndices;
				}
			}

			splitFaceDict[faceIndex] = new int[pieces.Count];
			for (var p = 0; p < pieces.Count; p++)
			{
				var sFace = builder.AddFace();
				sFace.PlaneIndex = planeIndex;
				sFace.TextureInfoIndex = textureInfoIndex;
				sFace.DisplacementIndex = -1;

				// Surface edges
				var piece = pieces[p];
				sFace.FirstEdgeIndexIndex = sourceBsp.FaceEdges.Count;
				sFace.NumEdgeIndices = piece.Length;
				for (var i = 0; i < piece.Length; i++)
					builder.AddEdge(hullVerts[piece[(i + 1) % piece.Length]], hullVerts[piece[i]], faceIndex);

				// Primitives
				sFace.FirstPrimitive = CreatePrimitive(vertices, pieceIndices[p], faceIndex);
				sFace.NumPrimitives = 1;

				splitFaceDict[faceIndex][p] = sourceBsp.Faces.Count - 1;
			}
		}

		// Gives each triangle vertices of its own, which sample its cell of the lightmap baked from its vertex colors
		private static (Vertex[] vertices, int[] indices) SplitTriangleVertices(Vertex[] vertices, int[] indices, VertexLitLightmap lightmap)
		{
			var split = new Vertex[indices.Length];
			for (var i = 0; i < indices.Length; i++)
			{
				split[i] = vertices[indices[i]];
				split[i].uv1 = lightmap.Coords[i];
			}

			return (split, Enumerable.Range(0, indices.Length).ToArray());
		}

		// Splits a convex hull into convex pieces of at most MAX_FACE_EDGES verts, fanned from hull vert 0.
		// Returns each piece's hull vert indices in hull order.
		private static List<int[]> SplitConvexHull(int vertCount)
		{
			var numPieces = (vertCount - 2 + MAX_FACE_EDGES - 3) / (MAX_FACE_EDGES - 2);
			var pieces = new List<int[]>();
			var start = 1;
			for (var p = 0; p < numPieces; p++)
			{
				var end = 1 + (int)Math.Round((p + 1) * (vertCount - 2) / (double)numPieces);
				var piece = new int[end - start + 2];
				for (var i = start; i <= end; i++)
					piece[i - start + 1] = i;

				pieces.Add(piece);
				start = end;
			}

			return pieces;
		}

		// Gives each triangle to the piece holding its centroid. A triangle may overhang its piece; decals clip to the piece's edge loop.
		private static int[][] AssignTrianglesToPieces(Vertex[] vertices, int[] indices, List<Vertex> hullVerts, List<int[]> pieces, Vector3 normal)
		{
			var pieceIndices = pieces.Select(_ => new List<int>()).ToArray();
			for (var i = 0; i + 2 < indices.Length; i += 3)
			{
				var centroid = (vertices[indices[i]].position + vertices[indices[i + 1]].position + vertices[indices[i + 2]].position) / 3f;

				var bestPiece = 0;
				var bestDistance = float.MaxValue;
				for (var p = 0; p < pieces.Count; p++)
				{
					var distance = GetDistanceOutsidePiece(centroid, hullVerts, pieces[p], normal);
					if (distance < bestDistance)
					{
						bestDistance = distance;
						bestPiece = p;
					}
				}

				pieceIndices[bestPiece].AddRange(new[] { indices[i], indices[i + 1], indices[i + 2] });
			}

			return pieceIndices.Select(x => x.ToArray()).ToArray();
		}

		// How far a point lies outside a convex hull piece, in units (<= 0 when inside)
		private static float GetDistanceOutsidePiece(Vector3 point, List<Vertex> hullVerts, int[] piece, Vector3 normal)
		{
			var origin = hullVerts[piece[0]].position;
			var winding = 0f;
			for (var i = 1; i + 1 < piece.Length; i++)
				winding += Vector3.Dot(Vector3.Cross(hullVerts[piece[i]].position - origin, hullVerts[piece[i + 1]].position - origin), normal);

			var sign = winding >= 0f ? 1f : -1f;
			var distance = float.MinValue;
			for (var i = 0; i < piece.Length; i++)
			{
				var a = hullVerts[piece[i]].position;
				var edge = hullVerts[piece[(i + 1) % piece.Length]].position - a;
				var length = edge.Length();
				if (length < 0.001f)
					continue;

				distance = Math.Max(distance, -sign * Vector3.Dot(Vector3.Cross(edge, point - a), normal) / length);
			}

			return distance;
		}

		// Draws a fog brush face as the fog shader's visible overlay stages (e.g. the scrolling cloud layers on
		// textures/sfx/hellfog) instead of dropping it. The overlay uses a sibling material (the fog texture name
		// is reserved for the Fog appearance material) and is left one-sided: Q3 fog shaders default to front-face
		// culling, so the overlay only shows on the boundary sides facing the viewer, never from inside the volume.
		// Returns false when the fog shader has no visible stages, so the caller drops the face as before.
		private bool TryCreateFogOverlayFace(int faceIndex)
		{
			var qFace = quakeBsp.Faces[faceIndex];
			if (!shaderDict.TryGetValue(qFace.Texture.Name, out var shader) || !MaterialConverter.FogShaderHasOverlay(shader))
				return false;

			var overlayName = MaterialConverter.GetFogOverlayTextureName(qFace.Texture.Name);
			if (builder.LookupTextureData(overlayName) < 0)
				builder.AddTextureData(overlayName);

			var sFace = builder.AddFace();
			sFace.PlaneIndex = CreatePlane(qFace);
			sFace.TextureInfoIndex = CreateTextureInfo(qFace, qFace.FirstIndexIndex, overlayName);
			sFace.DisplacementIndex = -1;

			// Surface edges
			(var surfEdgeIndex, var numEdges) = CreateSurfaceEdges(faceIndex);
			sFace.FirstEdgeIndexIndex = surfEdgeIndex;
			sFace.NumEdgeIndices = numEdges;

			// Primitives
			sFace.FirstPrimitive = CreatePrimitive(qFace.Vertices.ToArray(), qFace.Indices.ToArray(), faceIndex);
			sFace.NumPrimitives = 1;

			splitFaceDict[faceIndex] = new int[] { sourceBsp.Faces.Count - 1 };
			return true;
		}

		private bool IsFogFace(Face qFace)
		{
			return shaderDict.TryGetValue(qFace.Texture.Name, out var shader) && shader.fogParms != null;
		}

		private void ConvertFaces_SplitFaces()
		{
			if (!options.oldBSP)
			{
				builder.SetLumpVersion(Face.GetIndexForLump(sourceBsp.MapType), 2);
				builder.SetLumpVersion(Displacement.GetIndexForLump(sourceBsp.MapType), 1);
				builder.SetLumpVersion(Edge.GetIndexForLump(sourceBsp.MapType), 1);
				builder.SetLumpVersion(NumList.GetIndexForIndicesLump(sourceBsp.MapType, out _), 1);
			}
			else
				builder.SetLumpVersion(Face.GetIndexForLump(sourceBsp.MapType), 1);

			for (var faceIndex = 0; faceIndex < quakeBsp.Faces.Count; faceIndex++)
			{
				var qFace = quakeBsp.Faces[faceIndex];

				sourceBsp.Normals.Add(qFace.Normal);

				switch (qFace.Type)
				{
					case FaceType.Polygon:
					case FaceType.Mesh: // Used for Q3 models
					case FaceType.Billboard:
						ConvertPolygon_SplitFaces(faceIndex);
						break;
					case FaceType.Patch:
						ConvertPatch(faceIndex);
						break;
					default:
						logger.Log("Unsupported face type: " + qFace.Type);
						break;
				}
			}
		}

		private void ConvertPolygon_SplitFaces(int faceIndex)
		{
			// Create a face for each triangle
			var qFace = quakeBsp.Faces[faceIndex];

			// TODO: Remove ToArray() calls
			var vertices = qFace.Vertices.ToArray();
			var indices = qFace.Indices.ToArray();

			splitFaceDict[faceIndex] = new int[indices.Length / 3];

			for (var i = 0; i < indices.Length; i += 3)
			{
				var sFace = builder.AddFace();
				sFace.PlaneIndex = CreatePlane(qFace); // Quake faces don't have planes, so create one
				sFace.TextureInfoIndex = CreateTextureInfo(qFace, i);
				sFace.DisplacementIndex = -1;

				sFace.FirstEdgeIndexIndex = sourceBsp.FaceEdges.Count;
				sFace.NumEdgeIndices = 3;

				var v1 = vertices[indices[i]];
				var v2 = vertices[indices[i + 1]];
				var v3 = vertices[indices[i + 2]];

				builder.AddEdge(v1, v2, faceIndex);
				builder.AddEdge(v2, v3, faceIndex);
				builder.AddEdge(v3, v1, faceIndex);

				splitFaceDict[faceIndex][i / 3] = sourceBsp.Faces.Count - 1;
			}
		}

		// Displacements only collide as static world geometry, so a brush model's patches can't keep their collision
		private void MarkBrushModelPatchFaces()
		{
			for (var m = 1; m < quakeBsp.Models.Count; m++)
			{
				var model = quakeBsp.Models[m];
				for (var f = 0; f < model.NumFaces; f++)
				{
					var faceIndex = model.FirstFaceIndex + f;
					if (faceIndex >= 0 && faceIndex < quakeBsp.Faces.Count && quakeBsp.Faces[faceIndex].Type == FaceType.Patch)
						brushModelPatchFaces.Add(faceIndex);
				}
			}
		}

		private void ConvertPatch(int faceIndex)
		{
			var qFace = quakeBsp.Faces[faceIndex];

			if (brushModelPatchFaces.Contains(faceIndex))
			{
				// The engine draws nodraw primitives black
				if (IsNoDrawPatch(qFace))
					splitFaceDict[faceIndex] = Array.Empty<int>();
				else
					ConvertPatchAsPrimitive(faceIndex, skipCollision: true);
				return;
			}

			if (IsNoDrawPatch(qFace))
			{
				ConvertPatchAsCollision(faceIndex);
				return;
			}

			if (options.q3.patchesAsPrimitives)
			{
				ConvertPatchAsPrimitive(faceIndex);
				return;
			}

			var numPatchesWidth = ((int)qFace.PatchSize.X - 1) / 2;
			var numPatchesHeight = ((int)qFace.PatchSize.Y - 1) / 2;
			splitFaceDict[faceIndex] = new int[numPatchesWidth * numPatchesHeight];

			var currentPatch = 0;
			for (var y = 0; y < qFace.PatchSize.Y - 1; y += 2)
			{
				for (var x = 0; x < qFace.PatchSize.X - 1; x += 2)
				{
					var patchStartVertex = qFace.FirstVertexIndex + x + y * (int)qFace.PatchSize.X;
					var patchFaceIndex = CreatePatch(faceIndex, patchStartVertex);

					splitFaceDict[faceIndex][currentPatch] = patchFaceIndex;
					currentPatch++;
				}
			}
		}

		// A visible primitive face (per-vertex UVs, which displacements can't do) plus invisible collision
		// displacements. skipCollision omits the displacements (see MarkBrushModelPatchFaces).
		private void ConvertPatchAsPrimitive(int faceIndex, bool skipCollision = false)
		{
			var qFace = quakeBsp.Faces[faceIndex];
			var subPatchesX = ((int)qFace.PatchSize.X - 1) / 2;
			var subPatchesY = ((int)qFace.PatchSize.Y - 1) / 2;

			// Every face draws with its plane's normal, so environment maps would reflect a whole patch as flat
			var faceIndices = new List<int>();
			if (HasEnvironmentMap(qFace))
			{
				for (var y = 0; y < subPatchesY; y++)
				{
					for (var x = 0; x < subPatchesX; x++)
						faceIndices.Add(CreatePatchPrimitiveFace(faceIndex, x, y, 1, 1));
				}
			}
			else
			{
				faceIndices.Add(CreatePatchPrimitiveFace(faceIndex, 0, 0, subPatchesX, subPatchesY));
			}

			if (!skipCollision)
				faceIndices.AddRange(CreatePatchCollisionFaces(faceIndex));

			splitFaceDict[faceIndex] = faceIndices.ToArray();
		}

		// Square displacements tile the patch's grid (see ComputePatchGrids), so their cells and diagonals are exactly
		// the primitive's
		private List<int> CreatePatchCollisionFaces(int qFaceIndex)
		{
			var faceIndices = new List<int>();
			var qFace = quakeBsp.Faces[qFaceIndex];

			// The primitive pass may already have rewritten tool textures to the (tools/) invisible displacement material
			if (options.q3.noToolDisplacements && qFace.Texture.Name.StartsWith("tools/", StringComparison.OrdinalIgnoreCase))
				return faceIndices;

			var grid = patchGrids[qFaceIndex];
			var (positions, uvs, _) = EvaluatePatchGrid(qFaceIndex, grid.u, grid.v);
			var gridWidth = grid.u.Count;
			var covered = new bool[(grid.u.Count - 1) / MIN_DISP_CELLS, (grid.v.Count - 1) / MIN_DISP_CELLS];

			Vertex GridVertex(int col, int row) => new Vertex { position = positions[row * gridWidth + col], uv0 = uvs[row * gridWidth + col] };
			Vertex[] BlockCorners(int x, int y, int size)
			{
				var col = x * MIN_DISP_CELLS;
				var row = y * MIN_DISP_CELLS;
				var cells = size * MIN_DISP_CELLS;
				return new[] { GridVertex(col, row), GridVertex(col + cells, row), GridVertex(col + cells, row + cells), GridVertex(col, row + cells) };
			}

			for (var y = 0; y < covered.GetLength(1); y++)
			{
				for (var x = 0; x < covered.GetLength(0); x++)
				{
					if (covered[x, y])
						continue;

					var size = 1 << (MAX_DISP_POWER - MIN_DISP_POWER);
					while (size > 1 && !(IsUncoveredBlock(covered, x, y, size) && HasBasePlane(BlockCorners(x, y, size))))
						size /= 2;

					for (var by = y; by < y + size; by++)
					{
						for (var bx = x; bx < x + size; bx++)
							covered[bx, by] = true;
					}

					faceIndices.Add(CreatePatchCollisionFace(qFaceIndex, BlockCorners(x, y, size), positions, gridWidth, x * MIN_DISP_CELLS, y * MIN_DISP_CELLS, size * MIN_DISP_CELLS));
				}
			}

			return faceIndices;
		}

		private static bool IsUncoveredBlock(bool[,] covered, int x, int y, int size)
		{
			if (x + size > covered.GetLength(0) || y + size > covered.GetLength(1))
				return false;

			for (var by = y; by < y + size; by++)
			{
				for (var bx = x; bx < x + size; bx++)
				{
					if (covered[bx, by])
						return false;
				}
			}

			return true;
		}

		// A displacement's corners become its base face, which needs a plane
		private static bool HasBasePlane(Vertex[] corners)
		{
			for (var i = 0; i < 4; i++)
			{
				if (Vector3.Distance(corners[i].position, corners[(i + 1) % 4].position) < 1f)
					return false;
			}

			return Vector3.Cross(corners[0].position - corners[1].position, corners[0].position - corners[2].position).Length() > 1f;
		}

		// Corners of a rectangle of sub-patches, in the order CreatePatchFace winds them
		private Vertex[] GetSubPatchBlockCorners(Face qFace, int x, int y, int countX, int countY)
		{
			var patchWidth = (int)qFace.PatchSize.X;
			int ControlPoint(int subPatchX, int subPatchY) => qFace.FirstVertexIndex + 2 * subPatchX + 2 * subPatchY * patchWidth;

			return new[]
			{
				quakeBsp.Vertices[ControlPoint(x, y)],
				quakeBsp.Vertices[ControlPoint(x + countX, y)],
				quakeBsp.Vertices[ControlPoint(x + countX, y + countY)],
				quakeBsp.Vertices[ControlPoint(x, y + countY)]
			};
		}

		// A displacement over cells x cells of the patch grid from (firstCol, firstRow)
		private int CreatePatchCollisionFace(int qFaceIndex, Vertex[] corners, Vector3[] positions, int gridWidth, int firstCol, int firstRow, int cells)
		{
			var qFace = quakeBsp.Faces[qFaceIndex];
			var power = System.Numerics.BitOperations.Log2((uint)cells);

			var sFaceIndex = CreatePatchFace(corners, qFaceIndex, forceInvisible: true);

			var firstVertex = sourceBsp.DisplacementVertices.Count;
			for (var row = 0; row <= cells; row++)
			{
				for (var col = 0; col <= cells; col++)
				{
					var widthT = col / (float)cells;
					var heightT = row / (float)cells;
					var v1 = VectorUtil.LerpDouble(corners[0].position, corners[1].position, widthT);
					var v2 = VectorUtil.LerpDouble(corners[3].position, corners[2].position, widthT);
					builder.AddDisplacementVertex(positions[(firstRow + row) * gridWidth + firstCol + col] - VectorUtil.LerpDouble(v1, v2, heightT));
				}
			}

			var firstTriangle = builder.AddDisplacementTriangles(power);
			builder.AddDisplacement(sFaceIndex, corners[0].position, firstVertex, firstTriangle, power, GetMinTesselation(qFace));

			return sFaceIndex;
		}

		// Positions and UVs of the patch at every pair of grid parameters (see PatchGrid), rows of uParams
		private (Vector3[] positions, Vector2[] uvs, Vector2[] lightmapUVs) EvaluatePatchGrid(int qFaceIndex, IReadOnlyList<int> uParams, IReadOnlyList<int> vParams)
		{
			var qFace = quakeBsp.Faces[qFaceIndex];
			var patchWidth = (int)qFace.PatchSize.X;
			var subPatchesX = (patchWidth - 1) / 2;
			var subPatchesY = ((int)qFace.PatchSize.Y - 1) / 2;
			var hasVertexLitLightmap = vertexLitLightmaps.TryGetValue(qFaceIndex, out var vertexLitLightmap);
			var positions = new Vector3[uParams.Count * vParams.Count];
			var uvs = new Vector2[positions.Length];
			var lightmapUVs = new Vector2[positions.Length];
			var subPatches = new Dictionary<(int, int), (BezierPatch patch, Vector2[] uv0, Vector2[] uv1)>();

			for (var row = 0; row < vParams.Count; row++)
			{
				var (subY, s) = SplitPatchParam(vParams[row], subPatchesY);
				for (var col = 0; col < uParams.Count; col++)
				{
					var (subX, t) = SplitPatchParam(uParams[col], subPatchesX);
					if (!subPatches.TryGetValue((subX, subY), out var subPatch))
					{
						var start = qFace.FirstVertexIndex + 2 * subX + 2 * subY * patchWidth;
						subPatch = (new BezierPatch(GetPatchControlPoints(start, patchWidth)),
							GetPatchUVControlPoints(start, patchWidth, i => quakeBsp.Vertices[i].uv0),
							hasVertexLitLightmap ?
								GetPatchUVControlPoints(start, patchWidth, i => vertexLitLightmap.Coords[i - qFace.FirstVertexIndex]) :
								GetPatchUVControlPoints(start, patchWidth, i => quakeBsp.Vertices[i].uv1));
						subPatches[(subX, subY)] = subPatch;
					}

					var index = row * uParams.Count + col;
					positions[index] = subPatch.patch.GetPoint(t, s);
					uvs[index] = BezierPatch.GetUV(t, s, subPatch.uv0);
					lightmapUVs[index] = BezierPatch.GetUV(t, s, subPatch.uv1);
				}
			}

			return (positions, uvs, lightmapUVs);
		}

		private static (int subPatch, float t) SplitPatchParam(int param, int subPatches)
		{
			var subPatch = Math.Min(param / PATCH_PARAM_SCALE, subPatches - 1);
			return (subPatch, (param - subPatch * PATCH_PARAM_SCALE) / (float)PATCH_PARAM_SCALE);
		}

		private bool HasEnvironmentMap(Face qFace)
		{
			return shaderDict.TryGetValue(qFace.Texture.Name, out var shader) &&
				shader.stages.Any(x => x.bundles[0].tcGen == TexCoordGen.TCGEN_ENVIRONMENT_MAPPED);
		}

		// Each patch's grid is the vertices ioq3's renderer tessellates it to (see GetRendererPatchParams). Patches
		// sharing a sub-patch edge then sample it at the same points, and each side is padded to a whole number of
		// the smallest displacements. Also sets the --patchdisps powers.
		private void ComputePatchGrids()
		{
			var patchFaces = new List<int>();
			for (var i = 0; i < quakeBsp.Faces.Count; i++)
			{
				if (quakeBsp.Faces[i].Type == FaceType.Patch)
					patchFaces.Add(i);
			}

			var grids = new PatchGrid[patchFaces.Count];
			var depths = new int[patchFaces.Count];
			var edgeOwners = new Dictionary<(long, long, long, long, long, long, long, long, long), List<PatchEdge>>();
			for (var p = 0; p < patchFaces.Count; p++)
			{
				var qFace = quakeBsp.Faces[patchFaces[p]];
				var width = (int)qFace.PatchSize.X;
				var height = (int)qFace.PatchSize.Y;
				var points = new Vector3[width * height];
				for (var i = 0; i < points.Length; i++)
					points[i] = quakeBsp.Vertices[qFace.FirstVertexIndex + i].position;

				var (u, v) = GetRendererPatchParams(points, width, height);
				grids[p] = new PatchGrid(u, v);
				depths[p] = Math.Max(GetPatchParamDepth(u), GetPatchParamDepth(v));

				foreach (var (key, alongV, span, reversed) in GetSubPatchEdges(points, width, height))
				{
					if (!edgeOwners.TryGetValue(key, out var owners))
						edgeOwners[key] = owners = new List<PatchEdge>();
					owners.Add(new PatchEdge(p, alongV, span, reversed));
				}
			}

			var sharedEdges = edgeOwners.Values.Where(owners => owners.Count > 1).ToList();
			SetDisplacementPatchPowers(patchFaces, depths, sharedEdges);

			for (var changed = true; changed;)
			{
				changed = false;
				foreach (var owners in sharedEdges)
				{
					var fractions = owners.SelectMany(edge => GetEdgeFractions(grids[edge.patch], edge)).ToHashSet();
					foreach (var edge in owners)
						changed |= AddEdgeFractions(grids[edge.patch], edge, fractions);
				}

				foreach (var grid in grids)
					changed |= PadToDisplacementCells(grid.u) | PadToDisplacementCells(grid.v);
			}

			for (var p = 0; p < patchFaces.Count; p++)
				patchGrids[patchFaces[p]] = grids[p];
		}

		// --patchdisps gives every sub-patch of a patch the power of its finest span, at least the configured minimum.
		// Patches sharing a sub-patch edge take the larger, so both sample the seam at the same points.
		private void SetDisplacementPatchPowers(List<int> patchFaces, int[] depths, List<List<PatchEdge>> sharedEdges)
		{
			var group = Enumerable.Range(0, patchFaces.Count).ToArray();
			int Find(int x)
			{
				while (group[x] != x)
					x = group[x] = group[group[x]];
				return x;
			}

			foreach (var owners in sharedEdges)
			{
				foreach (var edge in owners.Skip(1))
					group[Find(edge.patch)] = Find(owners[0].patch);
			}

			var groupDepths = new Dictionary<int, int>();
			for (var p = 0; p < patchFaces.Count; p++)
				groupDepths[Find(p)] = Math.Max(groupDepths.GetValueOrDefault(Find(p)), depths[p]);

			for (var p = 0; p < patchFaces.Count; p++)
				patchPowers[patchFaces[p]] = Math.Clamp(groupDepths[Find(p)], options.q3.DisplacementPower, MAX_DISP_POWER);
		}

		// The edge's inner grid parameters as fractions of its sub-patch, counted from its canonical end
		private static IEnumerable<int> GetEdgeFractions(PatchGrid grid, PatchEdge edge)
		{
			var parameters = edge.alongV ? grid.v : grid.u;
			var start = edge.span * PATCH_PARAM_SCALE;
			return parameters
				.Where(x => x > start && x < start + PATCH_PARAM_SCALE)
				.Select(x => edge.reversed ? start + PATCH_PARAM_SCALE - x : x - start);
		}

		private static bool AddEdgeFractions(PatchGrid grid, PatchEdge edge, IEnumerable<int> fractions)
		{
			var parameters = edge.alongV ? grid.v : grid.u;
			var start = edge.span * PATCH_PARAM_SCALE;
			var changed = false;
			foreach (var fraction in fractions)
			{
				var param = edge.reversed ? start + PATCH_PARAM_SCALE - fraction : start + fraction;
				var index = parameters.BinarySearch(param);
				if (index < 0)
				{
					parameters.Insert(~index, param);
					changed = true;
				}
			}

			return changed;
		}

		// Splits the widest spans until the grid side is a whole number of MIN_DISP_CELLS
		private static bool PadToDisplacementCells(List<int> parameters)
		{
			var changed = false;
			while ((parameters.Count - 1) % MIN_DISP_CELLS != 0)
			{
				var widest = 0;
				for (var i = 1; i + 1 < parameters.Count; i++)
				{
					if (parameters[i + 1] - parameters[i] > parameters[widest + 1] - parameters[widest])
						widest = i;
				}

				if (parameters[widest + 1] - parameters[widest] < 2)
					break;

				parameters.Insert(widest + 1, (parameters[widest] + parameters[widest + 1]) / 2);
				changed = true;
			}

			return changed;
		}

		// The dyadic level of a grid's finest span: 0 for a whole sub-patch, 1 for halves...
		private static int GetPatchParamDepth(List<int> parameters)
		{
			var depth = 0;
			for (var i = 0; i + 1 < parameters.Count; i++)
			{
				var level = 0;
				while ((PATCH_PARAM_SCALE >> level) > parameters[i + 1] - parameters[i])
					level++;
				depth = Math.Max(depth, level);
			}

			return depth;
		}

		// Each sub-patch edge's three control points, in a direction-independent order quantized to 1/16 unit, with
		// the grid side and span it lies on and whether its canonical order runs against the grid
		private static IEnumerable<((long, long, long, long, long, long, long, long, long) key, bool alongV, int span, bool reversed)> GetSubPatchEdges(Vector3[] points, int width, int height)
		{
			((long, long, long, long, long, long, long, long, long), bool)? Key(int a, int b, int c)
			{
				long Q(float v) => (long)Math.Round(v * 16.0);
				var reversed = (points[a].X, points[a].Y, points[a].Z).CompareTo((points[c].X, points[c].Y, points[c].Z)) > 0;
				if (reversed)
					(a, c) = (c, a);

				var key = (Q(points[a].X), Q(points[a].Y), Q(points[a].Z), Q(points[b].X), Q(points[b].Y), Q(points[b].Z), Q(points[c].X), Q(points[c].Y), Q(points[c].Z));

				// A collapsed edge is a point many patches can share
				if ((key.Item1, key.Item2, key.Item3) == (key.Item7, key.Item8, key.Item9) && (key.Item1, key.Item2, key.Item3) == (key.Item4, key.Item5, key.Item6))
					return null;

				return (key, reversed);
			}

			for (var y = 0; y < height; y += 2)
			{
				for (var x = 0; x + 2 < width; x += 2)
				{
					if (Key(y * width + x, y * width + x + 1, y * width + x + 2) is { } edge)
						yield return (edge.Item1, false, x / 2, edge.Item2);
				}
			}

			for (var x = 0; x < width; x += 2)
			{
				for (var y = 0; y + 2 < height; y += 2)
				{
					if (Key(y * width + x, (y + 1) * width + x, (y + 2) * width + x) is { } edge)
						yield return (edge.Item1, true, y / 2, edge.Item2);
				}
			}
		}

		// The grid parameters of the columns and rows ioq3's R_SubdividePatchToGrid (r_subdivisions 4) tessellates a
		// patch to, in 1/PATCH_PARAM_SCALE of a sub-patch
		private static (List<int> u, List<int> v) GetRendererPatchParams(Vector3[] points, int width, int height)
		{
			var columns = new List<Vector3[]>();
			for (var x = 0; x < width; x++)
				columns.Add(Enumerable.Range(0, height).Select(y => points[y * width + x]).ToArray());

			var u = SubdividePatchColumns(columns);

			var rows = new List<Vector3[]>();
			for (var y = 0; y < height; y++)
				rows.Add(columns.Select(column => column[y]).ToArray());

			return (u, SubdividePatchColumns(rows));
		}

		// Splits curved spans of quadratic control columns in place, like R_SubdividePatchToGrid, and returns the
		// parameters of the columns it keeps: it drops the middle column of a flat span
		private static List<int> SubdividePatchColumns(List<Vector3[]> columns)
		{
			const float SUBDIVISIONS = 4f; // r_subdivisions
			const int MAX_GRID_SIZE = 65;

			var parameters = Enumerable.Range(0, columns.Count).Select(i => i * PATCH_PARAM_SCALE / 2).ToList();
			var flat = new HashSet<int>();

			for (var j = 0; j + 2 < columns.Count;)
			{
				var a = columns[j];
				var b = columns[j + 1];
				var c = columns[j + 2];

				var maxLength = 0f;
				for (var i = 0; i < a.Length; i++)
				{
					var mid = (a[i] + b[i] * 2 + c[i]) * 0.25f - a[i];
					var dir = c[i] - a[i];
					if (dir.LengthSquared() > 0)
						dir = Vector3.Normalize(dir);
					maxLength = Math.Max(maxLength, (mid - dir * Vector3.Dot(mid, dir)).Length());
				}

				if (maxLength < 0.1f)
				{
					flat.Add(parameters[j + 1]);
					j += 2;
					continue;
				}

				// Spans narrower than 4 have no integer quarter points
				if (columns.Count + 2 > MAX_GRID_SIZE || maxLength <= SUBDIVISIONS || parameters[j + 2] - parameters[j] < 4)
				{
					j += 2;
					continue;
				}

				var prev = new Vector3[a.Length];
				var next = new Vector3[a.Length];
				var midPoints = new Vector3[a.Length];
				for (var i = 0; i < a.Length; i++)
				{
					prev[i] = (a[i] + b[i]) * 0.5f;
					next[i] = (b[i] + c[i]) * 0.5f;
					midPoints[i] = (prev[i] + next[i]) * 0.5f;
				}

				var start = parameters[j];
				var end = parameters[j + 2];
				var middle = (start + end) / 2;
				columns[j + 1] = prev;
				columns.Insert(j + 2, midPoints);
				columns.Insert(j + 3, next);
				parameters[j + 1] = (start + middle) / 2;
				parameters.Insert(j + 2, middle);
				parameters.Insert(j + 3, (middle + end) / 2);
			}

			return parameters.Where(x => !flat.Contains(x)).ToList();
		}

		// One primitive face for a rectangle of sub-patches, on the same grid and triangle diagonals as their collision
		// displacements (see CreatePatchCollisionFaces), so what's drawn is what's collided with
		private int CreatePatchPrimitiveFace(int qFaceIndex, int firstX, int firstY, int countX, int countY)
		{
			var qFace = quakeBsp.Faces[qFaceIndex];
			var patchWidth = (int)qFace.PatchSize.X;
			var corners = GetSubPatchBlockCorners(qFace, firstX, firstY, countX, countY);
			var firstCorner = qFace.FirstVertexIndex + 2 * firstX + 2 * firstY * patchWidth;

			var grid = patchGrids[qFaceIndex];
			var uParams = GetPatchGridSpan(grid.u, firstX, countX);
			var vParams = GetPatchGridSpan(grid.v, firstY, countY);
			var firstCol = grid.u.IndexOf(uParams[0]);
			var firstRow = grid.v.IndexOf(vParams[0]);
			var gridWidth = uParams.Count;
			var gridHeight = vParams.Count;
			var (positions, uvs, lightmapUVs) = EvaluatePatchGrid(qFaceIndex, uParams, vParams);

			// Displacements split cells with an odd column + row of the whole patch grid along the other diagonal
			var indices = new int[(gridWidth - 1) * (gridHeight - 1) * 6];
			var triIndex = 0;
			var normalSum = Vector3.Zero;
			for (var row = 0; row < gridHeight - 1; row++)
			{
				for (var col = 0; col < gridWidth - 1; col++)
				{
					var i0 = col + row * gridWidth;
					var i1 = i0 + 1;
					var i2 = i0 + gridWidth;
					var i3 = i2 + 1;

					int[] cell = (firstCol + col + firstRow + row) % 2 == 0 ?
						new[] { i0, i3, i1, i0, i2, i3 } :
						new[] { i0, i2, i1, i1, i2, i3 };

					for (var k = 0; k < 6; k += 3)
					{
						normalSum -= Vector3.Cross(positions[cell[k + 1]] - positions[cell[k]], positions[cell[k + 2]] - positions[cell[k]]);
						indices[triIndex++] = cell[k];
						indices[triIndex++] = cell[k + 1];
						indices[triIndex++] = cell[k + 2];
					}
				}
			}

			var sFace = builder.AddFace();
			sFace.DisplacementIndex = -1;

			// Curved prims leave this plane, which turns off the engine's backface cull for the face
			var normal = normalSum.LengthSquared() > 0 ? Vector3.Normalize(normalSum) : qFace.Normal;
			var centroid = positions.Aggregate(Vector3.Zero, (sum, x) => sum + x) / positions.Length;
			sFace.PlaneIndex = builder.AddPlane(normal, Vector3.Dot(centroid, normal));

			var firstSubPatchCorners = new[] { quakeBsp.Vertices[firstCorner], quakeBsp.Vertices[firstCorner + 2], quakeBsp.Vertices[firstCorner + 2 * patchWidth] };
			(var uAxis, var vAxis) = GetTextureVectorsFromVertices(firstSubPatchCorners[0], firstSubPatchCorners[1], firstSubPatchCorners[2], normal);
			ReplaceToolTextureWithInvisibleDisplacement(qFace);
			sFace.TextureInfoIndex = CreateTextureInfo(qFace.Texture, uAxis, vAxis);

			sFace.FirstEdgeIndexIndex = sourceBsp.FaceEdges.Count;
			sFace.NumEdgeIndices = 4;
			builder.AddEdge(corners[0], corners[3], qFaceIndex);
			builder.AddEdge(corners[3], corners[2], qFaceIndex);
			builder.AddEdge(corners[2], corners[1], qFaceIndex);
			builder.AddEdge(corners[1], corners[0], qFaceIndex);

			if (options.q3.noToolDisplacements && qFace.Texture.Name.StartsWith("tools/", StringComparison.OrdinalIgnoreCase))
				return sourceBsp.Faces.Count - 1;

			sFace.FirstPrimitive = CreatePrimitive(positions, uvs, lightmapUVs, indices, qFaceIndex);
			sFace.NumPrimitives = 1;

			return sourceBsp.Faces.Count - 1;
		}

		private static List<int> GetPatchGridSpan(List<int> parameters, int first, int count)
		{
			return parameters.Where(x => x >= first * PATCH_PARAM_SCALE && x <= (first + count) * PATCH_PARAM_SCALE).ToList();
		}

		// q3map2 keeps patches with a nodraw shader (e.g. textures/common/cushion laid over a floor to stop fall
		// damage) for their collision alone. The engine draws every face that isn't a displacement whatever its
		// SURF_NODRAW flag, since VBSP never writes one, so a visible primitive would hide what's behind it.
		private static bool IsNoDrawPatch(Face qFace)
		{
			return ((Q3SurfaceFlags)qFace.Texture.Flags).HasFlag(Q3SurfaceFlags.SURF_NODRAW);
		}

		// Converts a nodraw patch (see IsNoDrawPatch) to just its invisible collision displacements.
		private void ConvertPatchAsCollision(int faceIndex)
		{
			splitFaceDict[faceIndex] = CreatePatchCollisionFaces(faceIndex).ToArray();
		}

		private int CreatePatch(int qFaceIndex, int patchStartVertex)
		{
			var qFace = quakeBsp.Faces[qFaceIndex];
			var patchWidth = (int)qFace.PatchSize.X;
			var faceVerts = new Vertex[]
			{
				quakeBsp.Vertices[patchStartVertex],
				quakeBsp.Vertices[patchStartVertex + 2],
				quakeBsp.Vertices[patchStartVertex + 2 + 2 * patchWidth],
				quakeBsp.Vertices[patchStartVertex + 2 * patchWidth]
			};

			var sFaceIndex = CreatePatchFace(faceVerts, qFaceIndex);
			CreatePatchDisplacement(sFaceIndex, faceVerts, patchWidth, patchStartVertex, qFaceIndex);

			return sFaceIndex;
		}

		private int CreatePatchFace(Vertex[] faceVerts, int faceIndex, bool forceInvisible = false)
		{
			var sFace = builder.AddFace();

			var dispIndex = sourceBsp.Displacements.Count;
			sFace.DisplacementIndex = dispIndex;

			// Create face plane
			var v1 = faceVerts[0].position - faceVerts[1].position;
			var v2 = faceVerts[0].position - faceVerts[2].position;
			var normal = Vector3.Cross(v1, v2).GetNormalized();
			var dist = Vector3.Dot(faceVerts[0].position, normal);
			sFace.PlaneIndex = builder.AddPlane(normal, dist);

			(var uAxis, var vAxis) = GetTextureVectorsFromVertices(faceVerts[0], faceVerts[1], faceVerts[3], normal);

			if (forceInvisible)
			{
				// Collision-only face: use the invisible displacement material so it doesn't render,
				// but preserve physics-relevant surface flags (e.g. SURF_SLICK) from the original
				// patch texture so slick ice physics still apply to the collision displacement.
				var qFace = quakeBsp.Faces[faceIndex];
				sFace.TextureInfoIndex = CreateInvisibleDisplacementTextureInfo(uAxis, vAxis, GetPhysicsSurfaceFlags(qFace.Texture));
			}
			else
			{
				var qFace = quakeBsp.Faces[faceIndex];
				ReplaceToolTextureWithInvisibleDisplacement(qFace);
				sFace.TextureInfoIndex = CreateTextureInfo(qFace.Texture, uAxis, vAxis);
			}

			// Create face edges
			sFace.FirstEdgeIndexIndex = sourceBsp.FaceEdges.Count;
			sFace.NumEdgeIndices = 4;

			builder.AddEdge(faceVerts[0], faceVerts[3], faceIndex);
			builder.AddEdge(faceVerts[3], faceVerts[2], faceIndex);
			builder.AddEdge(faceVerts[2], faceVerts[1], faceIndex);
			builder.AddEdge(faceVerts[1], faceVerts[0], faceIndex);

			return sourceBsp.Faces.Count - 1;
		}

		private void ReplaceToolTextureWithInvisibleDisplacement(Face qFace)
		{
			var texture = qFace.Texture;
			if (texture.Name.StartsWith("tools/", StringComparison.OrdinalIgnoreCase))
			{
				texture.Name = invisibleDisplacementTexture;
				if (builder.LookupTextureData(invisibleDisplacementTexture) < 0)
					builder.AddTextureData(invisibleDisplacementTexture);
			}
		}

		private void CreatePatchDisplacement(int sFaceIndex, Vertex[] faceVerts, int patchWidth, int patchStartVertex, int qFaceIndex)
		{
			var qFace = quakeBsp.Faces[qFaceIndex];
			if (options.q3.noToolDisplacements && qFace.Texture.Name.StartsWith("tools/", StringComparison.OrdinalIgnoreCase))
				return;

			var power = patchPowers[qFaceIndex];

			var startPosition = quakeBsp.Vertices[patchStartVertex].position;
			var firstVertex = CreateDisplacementVertices(faceVerts, patchWidth, patchStartVertex, power);
			var firstTriangle = builder.AddDisplacementTriangles(power);

			builder.AddDisplacement(sFaceIndex, startPosition, firstVertex, firstTriangle, power, GetMinTesselation(qFace));
		}

		private int GetMinTesselation(Face qFace)
		{
			var texture = qFace.Texture.Name;
			var minTess = -2147483648;

			if (shaderDict.TryGetValue(texture, out var shader) && shader.surfaceFlags.HasFlag(Q3SurfaceFlags.SURF_NONSOLID))
				minTess |= (int)DisplacementFlags.SURF_NOHULL_COLL | (int)DisplacementFlags.SURF_NORAY_COLL;
			else
				minTess |= (int)DisplacementFlags.SURF_NOBACKFACE_COLL; // Quake 3 patch collisions are one-sided

			return minTess;
		}

		private int CreateDisplacementVertices(Vertex[] faceVerts, int patchWidth, int patchStartVertex, int power)
		{
			var firstVertex = sourceBsp.DisplacementVertices.Count;

			var controlPoints = GetPatchControlPoints(patchStartVertex, patchWidth);
			var patch = new BezierPatch(controlPoints);

			// Create displacement vertices using bezier patch
			var subdiv = (1 << power) + 1;
			for (var y = 0; y < subdiv; y++)
			{
				for (var x = 0; x < subdiv; x++)
				{
					var widthT = x / (subdiv - 1f);
					var heightT = y / (subdiv - 1f);

					// Get point on quadratic bezier patch
					var point = patch.GetPoint(widthT, heightT);

					// Get interpolated position on face
					// Use scalar double lerp instead of Vector3.Lerp to avoid FMA rounding
					// differences in .NET 9+ that change the computed displacement offsets.
					var v1 = VectorUtil.LerpDouble(faceVerts[0].position, faceVerts[1].position, widthT);
					var v2 = VectorUtil.LerpDouble(faceVerts[3].position, faceVerts[2].position, widthT);
					var posOnFace = VectorUtil.LerpDouble(v1, v2, heightT);

					// Get point relative to face
					point -= posOnFace;

					builder.AddDisplacementVertex(point);
				}
			}

			return firstVertex;
		}

		// Get control points used to construct quadratic bezier patch
		private Vector3[] GetPatchControlPoints(int patchStartVertex, int patchWidth)
		{
			var controlPoints = new Vector3[9];
			for (var i = 0; i < 3; i++)
			{
				for (var j = 0; j < 3; j++)
				{
					controlPoints[i + j * 3] = quakeBsp.Vertices[patchStartVertex + i + j * patchWidth].position;
				}
			}

			return controlPoints;
		}

		// selector maps a Q3 vertex index to its UV
		private Vector2[] GetPatchUVControlPoints(int patchStartVertex, int patchWidth, Func<int, Vector2> selector)
		{
			var controlPoints = new Vector2[9];
			for (var i = 0; i < 3; i++)
			{
				for (var j = 0; j < 3; j++)
					controlPoints[i + j * 3] = selector(patchStartVertex + i + j * patchWidth);
			}
			return controlPoints;
		}

		private int CreatePrimitive(Vector3[] positions, Vector2[] uvs, Vector2[] lightmapUVs, int[] indices, int qFaceIndex)
		{
			// Normalize lightmap coords against the SAME rect that ConvertInternalLightmaps copies for
			// this face: the whole patch's control-point lightmap UV extents. The engine feeds a
			// primitive vertex's lightCoord straight to the lightmap sampler (it doesn't use the face's
			// LightmapStart/vecs for prims), so [0,1] must span exactly that copied rect. Using the
			// local tessellated sub-patch extents here instead shifts each sub-patch's lightmap sideways.
			(var lmStart, var lmEnd, var lightmapSize) = GetFaceLightmapBlock(qFaceIndex);
			var extents = lmEnd - lmStart;

			var lightmapCoords = new Vector2[positions.Length];
			for (var i = 0; i < positions.Length; i++)
				lightmapCoords[i] = ComputePrimLightmapCoord(lightmapUVs[i], lmStart, extents, lightmapSize);

			return builder.AddPrimitive(positions, uvs, lightmapCoords, indices);
		}

		private int CreatePrimitive(Vertex[] vertices, int[] indices, int qFaceIndex)
		{
			var positions = vertices.Select(x => x.position).ToArray();
			var uvs = vertices.Select(x => x.uv0).ToArray();
			var lightmapUVs = vertices.Select(x => x.uv1).ToArray();

			return CreatePrimitive(positions, uvs, lightmapUVs, indices, qFaceIndex);
		}

		private int CreatePlane(Face face)
		{
			var distance = Vector3.Dot(face.Vertices.First().position, face.Normal);
			return builder.AddPlane(face.Normal, distance);
		}

		// The luxel dimension (per axis) of the lightmap this face samples. Internal lightmaps use the
		// fixed 128x128 Q3 page; external lightmaps are per-shader images of varying size. This MUST match
		// the size ConvertExternalLightmaps uses for the same face's data copy and LightmapSize, or the
		// prim lightCoords won't line up with the copied block. (Uses size.X for both axes, like the rest
		// of the lightmap path - correct for square lightmaps, which is the norm.)
		private int GetFaceLightmapSize(Face qFace)
		{
			if (quakeBsp.Lightmaps.Data.Length > 0)
				return Q3_LIGHTMAP_SIZE;

			if (shaderDict.TryGetValue(qFace.Texture.Name, out var shader))
			{
				var stage = shader.stages.FirstOrDefault(x => x.bundles[0].tcGen == TexCoordGen.TCGEN_LIGHTMAP && x.bundles[0].images[0] != "$lightmap");
				if (stage != null && externalLightmaps.TryGetValue(stage.bundles[0].images[0], out var lmData))
					return (int)lmData.size.X;
			}

			return Q3_LIGHTMAP_SIZE;
		}

		// Computes a face's lightmap block in atlas luxel space: the start/end luxel coords and the atlas size
		// used to derive them. If the block would exceed what the engine can store/pack (MAX_LIGHTMAP_EXTENT),
		// it's downscaled uniformly to fit. Both the baked prim lightCoords (ComputePrimLightmapCoord) and the
		// copied lightmap luxels (ConvertExternalLightmaps) MUST derive from these same values, or they won't
		// line up. Lightmaps are low frequency, so the reduced resolution on an oversized surface isn't
		// noticeable. Internal Q3 lightmaps (128x128 pages) never exceed the limit, so this is a no-op for them.
		private (Vector2 lmStart, Vector2 lmEnd, float lightmapSize) GetFaceLightmapBlock(int qFaceIndex)
		{
			// Lightmaps baked from vertex colors place their coords in luxels
			if (vertexLitLightmaps.TryGetValue(qFaceIndex, out var vertexLitLightmap))
				return (Vector2.Zero, new Vector2(vertexLitLightmap.Width - 1, vertexLitLightmap.Height - 1), 1f);

			var qFace = quakeBsp.Faces[qFaceIndex];
			float lightmapSize = GetFaceLightmapSize(qFace);
			(var lmStart, var lmEnd) = GetLightmapExtents(qFace.Vertices, lightmapSize);
			var extents = lmEnd - lmStart;

			// The stored LightmapSize grows by 2*LIGHTMAP_BORDER for the guard band (see ConvertExternalLightmaps),
			// so the raw block must leave room for it. Use the border unconditionally (prim faces); displacement
			// faces use no border and so end up capped slightly more conservatively, which is harmless.
			var maxContent = MAX_LIGHTMAP_EXTENT - 2 * LIGHTMAP_BORDER;
			var maxAxis = Math.Max(extents.X, extents.Y);
			if (maxAxis > maxContent)
			{
				lightmapSize *= maxContent / maxAxis;
				(lmStart, lmEnd) = GetLightmapExtents(qFace.Vertices, lightmapSize);

				// floor/ceil after scaling can round the block a luxel or two back over the target; hard-clamp
				// the end so the padded stored size can never exceed the engine limit.
				if (lmEnd.X - lmStart.X > maxContent)
					lmEnd.X = lmStart.X + maxContent;
				if (lmEnd.Y - lmStart.Y > maxContent)
					lmEnd.Y = lmStart.Y + maxContent;
			}

			return (lmStart, lmEnd, lightmapSize);
		}

		// Maps a Quake 3 lightmap UV to the [0,1] lightCoord the engine expects for a prim-mesh vertex.
		// The engine (GenerateTexCoordsForPrimVerts) computes the final atlas coord as
		//   offset + lightCoord * (LightmapExtents / pageSize)
		// and allocates/samples a block of (LightmapExtents + 1) luxels. ConvertInternalLightmaps copies
		// that block with a LIGHTMAP_BORDER-luxel duplicated-edge border on every side, so the real luxels
		// sit at block indices [border .. border + origExtents] and LightmapExtents was grown by 2*border.
		//   lightCoord = (luxel - lmStart + border) / (origExtents + 2*border)
		// NOTE: NO +0.5 half-luxel term. Quake 3 lightmap st coords already sample luxel CENTERS
		// (uv1*lightmapSize == luxelIndex + 0.5), so 'uv1*lightmapSize - lmStart' is already the
		// center-relative position. The engine adds +0.5 for displacements only because there it derives
		// coords from world position (grid-relative); adding it here too double-counts and pushes every
		// vertex a full luxel toward the high edge, so the surface edge samples the q3map2 gutter/neighbour
		// luxel left by ceil(maxSt) -> lightmap bleed. 'extents' is the original (lmEnd - lmStart).
		private Vector2 ComputePrimLightmapCoord(Vector2 uv1, Vector2 lmStart, Vector2 extents, float lightmapSize)
		{
			var paddedX = extents.X + 2 * LIGHTMAP_BORDER;
			var paddedY = extents.Y + 2 * LIGHTMAP_BORDER;
			var coordX = paddedX != 0 ? (uv1.X * lightmapSize - lmStart.X + LIGHTMAP_BORDER) / paddedX : 0f;
			var coordY = paddedY != 0 ? (uv1.Y * lightmapSize - lmStart.Y + LIGHTMAP_BORDER) / paddedY : 0f;
			return new Vector2(coordX, coordY);
		}

		private (int surfEdgeIndex, int numEdges) CreateSurfaceEdges(int faceIndex)
		{
			var surfEdgeIndex = sourceBsp.FaceEdges.Count;

			var qFace = quakeBsp.Faces[faceIndex];
			var vertices = qFace.Vertices.ToArray();

			// Convert triangle meshes from Q3 to Source engine's edge loop format
			// Note: Some Q3 faces are concave polygons, so this approach does not always work
			var hullVerts = HullConverter.ConvertConvexHull(vertices, qFace.Normal);
			var numEdges = hullVerts.Count;

			// Note: Edges are continuous, so treating them as triangles will cause issues
			//for (var i = 0; i < indices.Length; i += 3)
			//{
			//	var v1 = vertices[indices[i]];
			//	var v2 = vertices[indices[i + 1]];
			//	var v3 = vertices[indices[i + 2]];

			//	var e1 = CreateEdge(v2, v1);
			//	var e2 = CreateEdge(v3, v2);
			//	var e3 = CreateEdge(v1, v3);

			//	sourceBsp.FaceEdges.Add(e1);
			//	sourceBsp.FaceEdges.Add(e2);
			//	sourceBsp.FaceEdges.Add(e3);
			//}

			for (var i = 0; i < hullVerts.Count; i++)
			{
				var nextIndex = (i + 1) % hullVerts.Count;
				builder.AddEdge(hullVerts[nextIndex], hullVerts[i], faceIndex);
			}

			return (surfEdgeIndex, numEdges);
		}

		private int CreateTextureInfo(Face qFace, int firstIndex, string nameOverride = null, int extraFlags = 0)
		{
			(var uAxis, var vAxis) = GetTextureVectors(qFace, firstIndex);
			return CreateTextureInfo(qFace.Texture, uAxis, vAxis, nameOverride, extraFlags);
		}

		// nameOverride points the texinfo (and its name->index lookup) at a different material than the source
		// texture's name, keeping the source texture's surface flags. Used for fog overlay faces, whose geometry
		// comes from a fog brush face but whose material is the sibling overlay (see TryCreateFogOverlayFace).
		private int CreateTextureInfo(Texture texture, Vector3 uAxis, Vector3 vAxis, string nameOverride = null, int extraFlags = 0)
		{
			var textureName = nameOverride ?? texture.Name;
			var flags = GetSourceSurfaceFlags(texture) | extraFlags;

			// Tool-textured patches keep their surface flags after being rewritten onto the shared
			// invisible displacement material, so they need its per-flag texdata variants too - see
			// GetInvisibleDisplacementTextureDataIndex.
			var textureDataIndex = textureName == invisibleDisplacementTexture ?
				GetInvisibleDisplacementTextureDataIndex(flags) :
				builder.LookupTextureData(textureName);

			// TODO: Get UV data from face vertices
			return builder.AddTextureInfo(uAxis, vAxis, uAxis / 32f, vAxis / 32f, flags, textureDataIndex, textureName);
		}

		// Texture info pointing at the invisible displacement material, used for collision-only
		// displacement faces (see CreatePatchCollisionFaces). physicsFlags carries surface flags
		// (e.g. SURF_SLICK) that must survive onto the collision surface even though it never renders.
		private int CreateInvisibleDisplacementTextureInfo(Vector3 uAxis, Vector3 vAxis, int physicsFlags = 0)
		{
			var textureDataIndex = GetInvisibleDisplacementTextureDataIndex(physicsFlags);
			// The engine gives every lit face its own block of lightmap page, drawn or not
			var flags = physicsFlags | (int)SourceSurfaceFlags.SURF_NOLIGHT;
			return builder.AddTextureInfo(uAxis, vAxis, uAxis / 32f, vAxis / 32f, flags, textureDataIndex);
		}

		// The engine ORs surface flags per-texdata, not per-texinfo, and displacements read their
		// collision flags from there. Every patch shares the invisible material, so to stop one
		// patch's SURF_SLICK/SURF_NOIMPACT from bleeding onto all of them we give each distinct
		// flag set its own texdata entry.
		private int GetInvisibleDisplacementTextureDataIndex(int surfaceFlags)
		{
			if (invisibleDispTexDataByFlags.TryGetValue(surfaceFlags, out var index))
				return index;

			if (surfaceFlags == 0)
			{
				// Default variant: share the name-keyed texdata so other callers dedupe against it.
				if (builder.LookupTextureData(invisibleDisplacementTexture) < 0)
					builder.AddTextureData(invisibleDisplacementTexture);

				index = builder.LookupTextureData(invisibleDisplacementTexture);
			}
			else
			{
				// Distinct texdata for this flag set, still resolving to the invisible material.
				index = builder.AddTextureDataVariant(invisibleDisplacementTexture);
			}

			invisibleDispTexDataByFlags[surfaceFlags] = index;
			return index;
		}

		// Source surface flags a Q3 texture contributes to its texinfo.
		private int GetSourceSurfaceFlags(Texture texture)
		{
			var q3Flags = (Q3SurfaceFlags)texture.Flags;
			var flags = 0;

			if (q3Flags.HasFlag(Q3SurfaceFlags.SURF_SLICK))
				flags |= (int)SourceSurfaceFlags.SURF_SLICK;

			var isVertexLit = shaderDict.TryGetValue(texture.Name, out var shader) && shader.GetVertexColorStage() != null;
			if (q3Flags.HasFlag(Q3SurfaceFlags.SURF_NOLIGHTMAP) && !isVertexLit)
				flags |= (int)SourceSurfaceFlags.SURF_NOLIGHT;

			// Reveal Source's global skybox on real sky surfaces (see IsSkySurface).
			if (IsSkySurface(texture))
				flags |= (int)(SourceSurfaceFlags.SURF_SKY | SourceSurfaceFlags.SURF_NOLIGHT | SourceSurfaceFlags.SURF_SKYNOEMIT);

			if (q3Flags.HasFlag(Q3SurfaceFlags.SURF_NODRAW))
				flags |= (int)SourceSurfaceFlags.SURF_NODRAW;

			if (q3Flags.HasFlag(Q3SurfaceFlags.SURF_NOIMPACT))
				flags |= (int)SourceSurfaceFlags.SURF_NOIMPACT;

			// Q3 leaves no marks on either
			if ((q3Flags & (Q3SurfaceFlags.SURF_NOMARKS | Q3SurfaceFlags.SURF_NOIMPACT)) != 0)
				flags |= (int)SourceSurfaceFlags.SURF_NODECALS;

			return flags;
		}

		// Surface flags that affect movement/physics and must be carried onto collision-only
		// displacements. Rendering/lighting flags are irrelevant for a non-rendering surface.
		private static int GetPhysicsSurfaceFlags(Texture texture)
		{
			var q3Flags = (Q3SurfaceFlags)texture.Flags;
			var flags = 0;

			if (q3Flags.HasFlag(Q3SurfaceFlags.SURF_SLICK))
				flags |= (int)SourceSurfaceFlags.SURF_SLICK;

			if (q3Flags.HasFlag(Q3SurfaceFlags.SURF_NOIMPACT))
				flags |= (int)SourceSurfaceFlags.SURF_NOIMPACT;

			return flags;
		}

		private (Vector3 uAxis, Vector3 vAxis) GetTextureVectors(Face qFace, int firstIndex)
		{
			var vertices = quakeBsp.Vertices;
			var indices = quakeBsp.Indices;

			var i0 = (int)indices[firstIndex];
			var i1 = (int)indices[firstIndex + 1];
			var i2 = (int)indices[firstIndex + 2];

			var v0 = vertices[qFace.FirstVertexIndex + i0];
			var v1 = vertices[qFace.FirstVertexIndex + i1];
			var v2 = vertices[qFace.FirstVertexIndex + i2];

			return GetTextureVectorsFromVertices(v0, v1, v2, qFace.Normal);
		}

		// Tangent basis vector derivation: https://www.cs.upc.edu/~virtual/G/1.%20Teoria/06.%20Textures/Tangent%20Space%20Calculation.pdf
		// Note: This only works for face-aligned textures. World-aligned textures will need to be handled differently
		private (Vector3 uAxis, Vector3 vAxis) GetTextureVectorsFromVertices(Vertex v0, Vertex v1, Vertex v2, Vector3 faceNormal)
		{
			var deltaPos1 = v1.position - v0.position;
			var deltaPos2 = v2.position - v0.position;

			var deltaUV1 = v1.uv0 - v0.uv0;
			var deltaUV2 = v2.uv0 - v0.uv0;

			var den = deltaUV1.X * deltaUV2.Y - deltaUV2.X * deltaUV1.Y;
			if (Math.Abs(den) < 0.01f)
				return GetTextureVectorsWithNormal(faceNormal);

			var r = 1f / den;
			var tangent = (deltaPos1 * deltaUV2.Y - deltaPos2 * deltaUV1.Y) * r / 32f;
			var binormal = (deltaPos2 * deltaUV1.X - deltaPos1 * deltaUV2.X) * r / 32f;

			return (tangent, binormal);
		}

		// Fallback for when faces have unusual uv deltas
		private (Vector3 uAxis, Vector3 vAxis) GetTextureVectorsWithNormal(Vector3 faceNormal)
		{
			var axis = SourceBspBuilder.GetPlaneAxis(faceNormal);
			switch (axis)
			{
				case PlaneBSP.AxisType.PlaneX:
				case PlaneBSP.AxisType.PlaneAnyX:
					return (new Vector3(0f, 2f, 0f), new Vector3(0f, 0f, -2f));
				case PlaneBSP.AxisType.PlaneY:
				case PlaneBSP.AxisType.PlaneAnyY:
					return (new Vector3(2f, 0f, 0f), new Vector3(0f, 0f, -2f));
				case PlaneBSP.AxisType.PlaneZ:
				case PlaneBSP.AxisType.PlaneAnyZ:
					return (new Vector3(2f, 0f, 0f), new Vector3(0f, -2f, 0f));
				default:
					return (new Vector3(0f, 0f, 0f), new Vector3(0f, 0f, 0f));
			}
		}

		private void ConvertLightmaps()
		{
			builder.SetLumpVersion(Lightmaps.GetIndexForLump(sourceBsp.MapType), 1);
			// Quake 3 draws every lightmap byte level, which the engine's LDR lightmap table rounds away in the dark
			sourceBsp.MapFlags.Flags |= LevelFlags.ExactLDRLightmaps;

			if (quakeBsp.Lightmaps.Data.Length > 0)
				ConvertInternalLightmaps();
			else if (externalLightmaps.Any())
				ConvertExternalLightmaps();
		}

		// True if the Q3 face was emitted as primitive mesh face(s) (lightCoords baked by the converter)
		// rather than displacement(s) (lightCoords computed at runtime by the engine). A Q3 face's split
		// faces are homogeneous in the cases that matter here: non-patch polygons -> prims; patches ->
		// prims (+ invisible collision disps, prim listed first), or displacements under --patchdisps.
		private bool FaceOutputUsesPrimitives(int qFaceIndex)
		{
			if (!splitFaceDict.TryGetValue(qFaceIndex, out var splitFaces) || splitFaces.Length == 0)
				return false;

			return sourceBsp.Faces[splitFaces[0]].NumPrimitives > 0;
		}

		private void ConvertInternalLightmaps()
		{
			var qLightmapData = quakeBsp.Lightmaps.Data;
			var lmColors = new List<ColorRGBExp32>();

			for (var faceIndex = 0; faceIndex < quakeBsp.Faces.Count; faceIndex++)
			{
				if (vertexLitLightmaps.TryGetValue(faceIndex, out var vertexLitLightmap))
				{
					AddVertexLitLightmap(faceIndex, vertexLitLightmap, lmColors);
					continue;
				}

				var qFace = quakeBsp.Faces[faceIndex];
				var lmIndex = qFace.Lightmap;
				if (lmIndex < 0)
					continue;

				// Unsupported face types (e.g. Billboard) are never added to splitFaceDict during face
				// conversion. Skip them here so we don't append orphan luxels or throw on the lookup below.
				if (!splitFaceDict.TryGetValue(faceIndex, out var splitFaces) || splitFaces.Length == 0)
					continue;

				(var lmStart, var lmEnd) = GetLightmapExtents(qFace.Vertices, Q3_LIGHTMAP_SIZE);
				var lmSize = lmEnd - lmStart;

				// TODO: Faces need to be split since Source lightmaps only go up to 35x35 luxels whereas Q3 goes up to 128x128
				//if (lmSize.X - 1 > 35 || lmSize.Y - 1 > 35)
				//	continue;

				var q3LightmapSize = Q3_LIGHTMAP_SIZE * Q3_LIGHTMAP_SIZE * 3;
				var q3LightmapOffset = lmIndex * q3LightmapSize;

				var sourceLightmapOffset = lmColors.Count * 4;

				// Only primitive faces get the guard-band border: their lightCoords are baked by the
				// converter (ComputePrimLightmapCoord) and shifted inward to match it. Displacement faces
				// have their lightCoords computed at runtime by the engine (SurfComputeLightmapCoordinate),
				// which is border-unaware, so a border there would just shift their lightmap into the
				// duplicated edge. See FaceOutputUsesPrimitives.
				var border = FaceOutputUsesPrimitives(faceIndex) ? LIGHTMAP_BORDER : 0;

				// Add lightmap colors. The engine allocates/samples a block of (extents + 1) luxels in
				// BOTH dimensions (RegisterLightmappedSurface). Expand the copied rect by 'border' on every
				// side, clamping the source luxel to [lmStart, lmEnd] so the border duplicates the nearest
				// edge color (a clamp-to-edge guard band that stops bilinear bleed from the neighbouring
				// block). Copying lmStart..lmEnd inclusive (<=) on both axes matches the (extents+1) block.
				for (var y = (int)lmStart.Y - border; y <= (int)lmEnd.Y + border; y++)
				{
					// Clamp to the face's rect, then to the page bounds: lmEnd = ceil(uvMax*128) can be one
					// past the last valid luxel when a face's lightmap UV reaches the page edge, which would
					// otherwise read into the adjacent lightmap page (or past the lump on the last page).
					var sy = Math.Clamp(Math.Clamp(y, (int)lmStart.Y, (int)lmEnd.Y), 0, Q3_LIGHTMAP_SIZE - 1);
					for (var x = (int)lmStart.X - border; x <= (int)lmEnd.X + border; x++)
					{
						var sx = Math.Clamp(Math.Clamp(x, (int)lmStart.X, (int)lmEnd.X), 0, Q3_LIGHTMAP_SIZE - 1);
						var index = sx + (sy * Q3_LIGHTMAP_SIZE);

						var color = ColorUtil.ConvertQ3LightmapToColorRGBExp32(
							qLightmapData[q3LightmapOffset + index * 3 + 0],
							qLightmapData[q3LightmapOffset + index * 3 + 1],
							qLightmapData[q3LightmapOffset + index * 3 + 2],
							options.q3.brightness,
							options.q3.clampOverbright);

						lmColors.Add(color);
					}
				}

				// Update face lightmap info. LightmapSize grows by 2*border to account for the guard band;
				// ComputePrimLightmapCoord shifts prim vertices inward by the same border so they sample the
				// real (interior) luxels.
				foreach (var splitFaceIndex in splitFaces)
				{
					var sFace = sourceBsp.Faces[splitFaceIndex];
					sFace.Lightmap = sourceLightmapOffset;
					sFace.LightmapStart = builder.GetLightmapStart(sFace);
					sFace.LightmapSize = new Vector2(lmSize.X + 2 * border, lmSize.Y + 2 * border);
				}
			}

			builder.SetLightmaps(lmColors);
		}

		private void ConvertExternalLightmaps()
		{
			var lmColors = new List<ColorRGBExp32>();

			for (var faceIndex = 0; faceIndex < quakeBsp.Faces.Count; faceIndex++)
			{
				if (vertexLitLightmaps.TryGetValue(faceIndex, out var vertexLitLightmap))
				{
					AddVertexLitLightmap(faceIndex, vertexLitLightmap, lmColors);
					continue;
				}

				var qFace = quakeBsp.Faces[faceIndex];
				var texture = qFace.Texture.Name;
				if (!shaderDict.TryGetValue(texture, out var shader))
					continue;

				var stage = shader.stages.FirstOrDefault(x => x.bundles[0].tcGen == TexCoordGen.TCGEN_LIGHTMAP && x.bundles[0].images[0] != "$lightmap");
				if (stage == null)
					continue;

				var lmImage = stage.bundles[0].images[0];
				if (!externalLightmaps.TryGetValue(lmImage, out var lmData))
					continue;

				// Unsupported face types (e.g. Billboard) are never added to splitFaceDict during face
				// conversion. Skip them here so we don't append orphan luxels or throw on the lookup below.
				if (!splitFaceDict.TryGetValue(faceIndex, out var splitFaces) || splitFaces.Length == 0)
					continue;

				// lmStart/lmEnd/lightmapSize are in the (possibly downscaled) atlas space GetFaceLightmapBlock
				// caps to the engine's max lightmap extent; the same values feed the baked prim lightCoords.
				(var lmStart, var lmEnd, var lightmapSize) = GetFaceLightmapBlock(faceIndex);
				var lmSize = lmEnd - lmStart;

				var lightmapOffset = lmColors.Count * 4;

				// Guard-band border only for primitive faces; see ConvertInternalLightmaps for the rationale.
				var border = FaceOutputUsesPrimitives(faceIndex) ? LIGHTMAP_BORDER : 0;
				var lmWidth = (int)lmData.size.X;
				var lmHeight = (int)lmData.size.Y;
				// When the block was downscaled, its luxel coords live in a smaller atlas (lightmapSize); map
				// each back to the original image to read its color. Without scaling this ratio is 1.
				var readScaleX = lmWidth / lightmapSize;
				var readScaleY = lmHeight / lightmapSize;
				for (var y = (int)lmStart.Y - border; y <= (int)lmEnd.Y + border; y++)
				{
					// Clamp to the face's rect (so the border duplicates the edge luxel), then map to the source
					// image and clamp to its bounds: lmEnd = ceil(uvMax*size) can be one past the last valid luxel
					// when a face's lightmap UV reaches the image edge, which would index past the end of the
					// (single) external lightmap image -> IndexOutOfRange.
					var cy = Math.Clamp(y, (int)lmStart.Y, (int)lmEnd.Y);
					var sy = Math.Clamp((int)Math.Round(cy * readScaleY), 0, lmHeight - 1);
					for (var x = (int)lmStart.X - border; x <= (int)lmEnd.X + border; x++)
					{
						var cx = Math.Clamp(x, (int)lmStart.X, (int)lmEnd.X);
						var sx = Math.Clamp((int)Math.Round(cx * readScaleX), 0, lmWidth - 1);
						var index = sx + sy * lmWidth;

						var color = ColorUtil.ConvertQ3LightmapToColorRGBExp32(
							lmData.data[index * 3 + 0],
							lmData.data[index * 3 + 1],
							lmData.data[index * 3 + 2],
							options.q3.brightness,
							options.q3.clampOverbright,
							external: true); // External lightmaps are drawn without the overbright

						lmColors.Add(color);
					}
				}

				foreach (var splitFaceIndex in splitFaces)
				{
					var sFace = sourceBsp.Faces[splitFaceIndex];
					sFace.Lightmap = lightmapOffset;
					sFace.LightmapStart = builder.GetLightmapStart(sFace);
					sFace.LightmapSize = new Vector2(lmSize.X + 2 * border, lmSize.Y + 2 * border);
				}
			}

			builder.SetLightmaps(lmColors);
		}

		// Copies a lightmap baked from vertex colors, with the guard band of ConvertInternalLightmaps
		private void AddVertexLitLightmap(int faceIndex, VertexLitLightmap lightmap, List<ColorRGBExp32> lmColors)
		{
			if (!splitFaceDict.TryGetValue(faceIndex, out var splitFaces) || splitFaces.Length == 0)
				return;

			var lightmapOffset = lmColors.Count * 4;
			var border = FaceOutputUsesPrimitives(faceIndex) ? LIGHTMAP_BORDER : 0;
			for (var y = -border; y < lightmap.Height + border; y++)
			{
				var sy = Math.Clamp(y, 0, lightmap.Height - 1);
				for (var x = -border; x < lightmap.Width + border; x++)
				{
					var sx = Math.Clamp(x, 0, lightmap.Width - 1);
					lmColors.Add(ColorUtil.PackLinearLightmapColor(lightmap.Luxels[sx + sy * lightmap.Width]));
				}
			}

			foreach (var splitFaceIndex in splitFaces)
			{
				var sFace = sourceBsp.Faces[splitFaceIndex];
				sFace.Lightmap = lightmapOffset;
				sFace.LightmapStart = builder.GetLightmapStart(sFace);
				sFace.LightmapSize = new Vector2(lightmap.Width - 1 + 2 * border, lightmap.Height - 1 + 2 * border);
			}
		}

		private (Vector2, Vector2) GetLightmapExtents(IEnumerable<Vertex> vertices, float lightmapSize)
		{
			var uvMin = new Vector2(float.MaxValue, float.MaxValue);
			var uvMax = new Vector2(float.MinValue, float.MinValue);
			foreach (var vert in vertices)
			{
				if (vert.uv1.X < uvMin.X)
					uvMin.X = vert.uv1.X;
				if (vert.uv1.Y < uvMin.Y)
					uvMin.Y = vert.uv1.Y;

				if (vert.uv1.X > uvMax.X)
					uvMax.X = vert.uv1.X;
				if (vert.uv1.Y > uvMax.Y)
					uvMax.Y = vert.uv1.Y;
			}

			var lmStart = new Vector2((int)Math.Floor(uvMin.X * lightmapSize), (int)Math.Floor(uvMin.Y * lightmapSize));
			var lmEnd = new Vector2((int)Math.Ceiling(uvMax.X * lightmapSize), (int)Math.Ceiling(uvMax.Y * lightmapSize));

			return (lmStart, lmEnd);
		}

		private void ConvertLightGrid()
		{
			var lightGridConverter = new LightGridConverter(quakeBsp, sourceBsp, options.q3.brightness, options.q3.clampOverbright);
			lightGridConverter.Convert();
		}

		private bool GeneratesVisData => quakeBsp.Visibility.Data.Length == 0 && options.q3.vis != VisMode.None;

		private void ConvertVisData()
		{
			if (quakeBsp.Visibility.Data.Length == 0) // No VisData
			{
				sourceBsp.Visibility.Data = (GeneratesVisData ? GenerateVisData() : null) ?? new byte[0];
				return;
			}

			var visDataList = new List<byte>();

			var numClusters = quakeBsp.Visibility.NumClusters;
			var clusterSize = quakeBsp.Visibility.ClusterSize;
			var numClusterBytes = (numClusters + 7) >> 3; // Number of bytes to store each cluster bit

			var byteOffsets = new int[numClusters][];
			var visDataStartLength = 4 + numClusters * 8; // Byte length of numClusters and byteOffsets
			var currentOffset = visDataStartLength;

			// Get byte offsets and vis data
			for (var i = 0; i < numClusters; i++)
			{
				byteOffsets[i] = new int[2];
				byteOffsets[i][0] = currentOffset; // PVS offset
				byteOffsets[i][1] = currentOffset; // PAS offset (PVS and PAS share the same data for now since the Quake BSP does not have any info on sound detection)

				var vecOffset = 8 + i * clusterSize;
				var uncompressed = new byte[numClusterBytes]; // Note: Use numClusterBytes instead of clusterSize since Source engine expects the length of the vis data to not exceed the number of cluster bits
				Buffer.BlockCopy(quakeBsp.Visibility.Data, vecOffset, uncompressed, 0, numClusterBytes);
				var compressed = Visibility.Compress(uncompressed); // This will compress Q3 vis data into something compatible for Source engine

				visDataList.AddRange(compressed);

				currentOffset += compressed.Length;
			}

			// Copy numClusters and byteOffsets to visData buffer
			var visData = new byte[visDataStartLength + visDataList.Count];
			BitConverter.GetBytes(numClusters).CopyTo(visData, 0);
			for (var i = 0; i < numClusters; i++)
			{
				BitConverter.GetBytes(byteOffsets[i][0]).CopyTo(visData, 4 + i * 8);
				BitConverter.GetBytes(byteOffsets[i][1]).CopyTo(visData, 8 + i * 8);
			}

			// Copy visData
			visDataList.CopyTo(visData, visDataStartLength);

			sourceBsp.Visibility.Data = visData;
		}

		// Maps compiled without vis still number their leaves' clusters. The portals between them are rebuilt from the Q3
		// tree, which the Source BSP has node for node and leaf for leaf.
		private byte[]? GenerateVisData()
		{
			var vvis = MomentumTools.Find("vvis.exe", options.q3.vvisPath, options.outputDir);
			if (vvis == null)
			{
				logger.Log("Warning: vvis.exe wasn't found, so the map, compiled without visibility, is drawn whole everywhere (pass the one in Momentum Mod's bin/win64 folder with --vvis)");
				return null;
			}

			var leafClusters = quakeBsp.Leaves.Select(leaf => leaf.Visibility).ToList();
			if (quakeBsp.Nodes.Count == 0 || leafClusters.DefaultIfEmpty(-1).Max() < 1)
				return null;

			var planes = quakeBsp.Planes.Select(plane => new TreePortals.TreePlane(ToVector3d(plane.Normal), plane.Distance)).ToList();
			var nodes = quakeBsp.Nodes.Select(node => new TreePortals.TreeNode(node.PlaneIndex, node.Child1Index, node.Child2Index)).ToList();
			var world = quakeBsp.Models[0];
			var headNode = quakeBsp.Nodes[0];
			var mins = ToVector3d(Vector3.Min(world.Minimums, headNode.Minimums));
			var maxs = ToVector3d(Vector3.Max(world.Maximums, headNode.Maximums));

			var clusterPortals = TreePortals.Build(planes, nodes, 0, leafClusters, mins, maxs);

			// Filled like q3map2 fills the outside of maps that don't leak, since vvis takes hours to flow through it
			var voidClusters = clusterPortals.FindVoid(GetEntityClusters(planes, nodes, leafClusters));
			if (voidClusters.Count > 0)
				logger.Log($"Filling the void around the map ({voidClusters.Count} clusters), which it leaks into");

			// The engine counts the clusters up to the highest a leaf has, which the visibility's count must match
			var newClusters = new int[clusterPortals.NumClusters];
			var numClusters = 0;
			for (var cluster = 0; cluster < newClusters.Length; cluster++)
				newClusters[cluster] = voidClusters.Contains(cluster) ? -1 : numClusters++;
			var portals = clusterPortals.Portals
				.Where(portal => newClusters[portal.FrontCluster] >= 0)
				.Select(portal => portal with { FrontCluster = newClusters[portal.FrontCluster], BackCluster = newClusters[portal.BackCluster] })
				.ToList();

			logger.Log($"Computing visibility from {portals.Count} portals between {numClusters} clusters");
			VvisResult? result;
			using (var compiler = new VvisCompiler(vvis, logger, progress, builder, quakeBsp.MapName, numClusters, portals))
				result = RunVvis(compiler, numClusters);
			if (result == null)
				return null;

			for (var i = 0; i < sourceBsp.Leaves.Count; i++)
			{
				var leaf = sourceBsp.Leaves[i];
				if (leaf.Visibility >= 0 && leaf.Visibility < newClusters.Length)
					leaf.Visibility = newClusters[leaf.Visibility];
			}

			return result.Value.VisData;
		}

		// Total clusters seen in the fast visibility above which the full one takes hours (2.4 million took vvis 5 seconds,
		// 32 million over 10 minutes)
		private const long MaxFullVisClusters = 10_000_000;
		private static readonly TimeSpan FullVisTimeLimit = TimeSpan.FromMinutes(5);

		private VvisResult? RunVvis(VvisCompiler compiler, int numClusters)
		{
			switch (options.q3.vis)
			{
				case VisMode.Full:
					return compiler.Run(fast: false, timeLimit: null, 0, 20);
				case VisMode.Fast:
					return compiler.Run(fast: true, timeLimit: null, 0, 10);
			}

			var fastResult = compiler.Run(fast: true, timeLimit: null, 0, 30);
			if (fastResult == null)
				return null;

			if (fastResult.Value.VisibleClusters > MaxFullVisClusters)
			{
				logger.Log($"Using the fast visibility, which draws more: its clusters could see {fastResult.Value.VisibleClusters / numClusters} of the {numClusters} each, too many to compute the full visibility in reasonable time (--vis full does anyway)");
				return fastResult;
			}

			var fullResult = compiler.Run(fast: false, FullVisTimeLimit, 10, 30);
			if (fullResult == null)
				logger.Log($"Using the fast visibility, which draws more: the full visibility took over {FullVisTimeLimit.TotalMinutes} minutes (--vis full waits for it)");

			return fullResult ?? fastResult;
		}

		// The clusters entities' origins are in. Brush entities without one, like triggers, often stick out into the void.
		private HashSet<int> GetEntityClusters(List<TreePortals.TreePlane> planes, List<TreePortals.TreeNode> nodes, List<int> leafClusters)
		{
			var result = new HashSet<int>();
			foreach (var entity in quakeBsp.Entities)
			{
				if (entity.ClassName == "worldspawn" || !entity.ContainsKey("origin"))
					continue;

				var cluster = leafClusters[TreePortals.FindLeaf(planes, nodes, 0, ToVector3d(entity.Origin))];
				if (cluster >= 0)
					result.Add(cluster);
			}

			return result;
		}

		private static Vector3d ToVector3d(Vector3 vector) => new Vector3d(vector.X, vector.Y, vector.Z);

	}
}
