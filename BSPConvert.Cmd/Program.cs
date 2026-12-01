using BSPConvert.Lib;
using BSPConvert.Lib.GoldSrc;
using BSPConvert.Lib.Vis;
using CommandLine;
using CommandLine.Text;
using System.Reflection;

namespace BSPConvert.Cmd
{
	internal class Program
	{
		class Options
		{
			[Option("nopak", Required = false, HelpText = "Export materials into folders instead of embedding them in the BSP.")]
			public bool NoPak { get; set; }

			[Option("compress", Required = false, HelpText = "LZMA compress the converted BSP.")]
			public bool Compress { get; set; }

			[Option("notooldisps", Required = false, HelpText = "Skip converting patches with tool textures to displacements.")]
			public bool NoToolDisplacements { get; set; }

			[Option("patchdisps", Required = false, HelpText = "Convert patches to displacements instead of primitive meshes (curved collision, no per-vertex UV/lightmap, not entity-attachable).")]
			public bool PatchesAsDisplacements { get; set; }

			[Option("subdiv", Required = false, Default = 2, HelpText = "Minimum displacement subdivisions [2-4] of patches converted with --patchdisps. Curved patches get more, up to 4, where Quake 3 draws them finer.")]
			public int DisplacementPower { get; set; }

			[Option("mindmg", Required = false, Default = 50, HelpText = "Minimum damage for trigger_hurt to respawn player.")]
			public int MinDamageToRespawnPlayer { get; set; }

			[Option("lavatriggers", Required = false, HelpText = "Duplicate Quake 3 lava brushes into trigger_hurt volumes that kill/respawn the player on contact.")]
			public bool LavaTriggers { get; set; }

			[Option("fogobb", Required = false, HelpText = "Use legacy obb_volumefog entities instead of the default Fog shader. Handles arbitrary brush shapes but can flicker on thin volumes.")]
			public bool UseObbFog { get; set; }

			[Option("fogminheight", Required = false, Default = 256f, HelpText = "Minimum vertical height (units) for converted fog volumes. Thin fog layers are expanded downward to this height so they span enough view froxels to reduce flickering. Only used with --fogobb.")]
			public float FogMinHeight { get; set; }

			[Option("nofogoverlay", Required = false, HelpText = "Don't draw fog shader visible stages (e.g. scrolling clouds) as an overlay face; fog brush faces are just dropped.")]
			public bool NoFogOverlay { get; set; }

			[Option("nozones", Required = false, HelpText = "Ignore timer zone triggers.")]
			public bool IgnoreZones { get; set; }

			[Option("clampoverbright", Required = false, HelpText = "Apply Quake 3's hue-preserving overbright clamp to lightmaps, flattening over-bright highlights toward white instead of letting the engine's 4x overbright blow past white.")]
			public bool ClampOverbright { get; set; }

			[Option("q3gamma", Required = false, Default = 1f, HelpText = "Quake 3 only: the r_gamma video setting the map's lighting is matched to, which brightens dark lighting [0.5-3]. Quake 3's default is 1.")]
			public float Q3Gamma { get; set; }

			[Option("mapoverbrightbits", Required = false, Default = 2, HelpText = "Quake 3 only: the r_mapOverBrightBits setting the map's lighting is matched to, which draws it 2^n as bright. Quake 3's default is 2 (4x).")]
			public int MapOverBrightBits { get; set; }

			[Option("minlight", Required = false, Default = 0, HelpText = "The least light the map's lightmaps and model lighting get [0-255 per color channel], like the map compilers' -minlight, before the gamma and brightness settings. Evens out dark, splotchy lighting, which a high gamma brings out. For Quake 3 and GoldSrc maps.")]
			public int MinLight { get; set; }

			[Option("scale", Required = false, Default = 1f, HelpText = "Uniformly scale the map's geometry and entity positions by this factor (e.g. 2 doubles the world size). Mover speed/wait times, jump pad and teleport velocities, and other gameplay-tuning values are not scaled and may need manual retuning to feel the same at the new size.")]
			public float Scale { get; set; }

			//[Option("oldbsp", Required = false, HelpText = "Use BSP version 20 (HL2 / CS:S).")]
			//public bool OldBSP { get; set; }

			[Option("noanim", Required = false, HelpText = "Disable baking Q3 multi-pass / animated shaders (scrolling liquids, layered effects, animMaps) into animated flipbook textures.")]
			public bool NoAnim { get; set; }

			[Option("animbudget", Required = false, Default = 16.0f, HelpText = "Target max size (MB) of each baked animated VTF. The master quality knob: resolution adapts down as the seamless loop needs more frames so total size stays near this (mips add ~33% on top). Higher = sharper/longer loops but larger files.")]
			public float AnimBudgetMB { get; set; }

			[Option("animmaxres", Required = false, Default = 512, HelpText = "Sharpness ceiling (px) for baked animated textures. The bake never exceeds this resolution even when the size budget would allow it.")]
			public int AnimMaxRes { get; set; }

			[Option("animfps", Required = false, Default = 16, HelpText = "Playback fps (smoothness) of baked animated textures. When the seamless loop needs more than --animmaxframes at this fps, the animation is sped up to fit rather than dropped below this fps.")]
			public int AnimFps { get; set; }

			[Option("animmaxframes", Required = false, Default = 512, HelpText = "Hard cap on baked frame count. When the loop's true length exceeds this at --animfps, the animation is compressed (plays faster) while staying seamless.")]
			public int AnimMaxFrames { get; set; }

			[Option("animalpha", Required = false, Default = 1.0f, HelpText = "Translucency [0-1] for baked liquids. 1 (default) derives per-texel translucency from each texture's alpha/luminance; below 1 uses a flat constant alpha (lower = more see-through).")]
			public float AnimAlpha { get; set; }

			[Option("q3mod", Required = false, HelpText = "Quake 3 mod whose content maps use besides Quake 3's: its folder in Q3Mods, e.g. missionpack for Team Arena, or baseq3 for Quake 3's content alone. Detected by default from the textures the map uses that neither it nor Quake 3 has.")]
			public string Q3Mod { get; set; }

			[Option("vis", Required = false, Default = VisMode.Auto, HelpText = "Quake 3 only: how vvis computes the visibility of maps compiled without it, which otherwise draw the whole map everywhere: full (the least drawn, but hours on maps with large open areas), fast (quick, draws more), auto (full, unless the fast visibility shows it would take too long) or none.")]
			public VisMode Vis { get; set; }

			[Option("vvis", Required = false, HelpText = "Quake 3 only: path to the vvis.exe that computes the visibility of maps compiled without it (in Momentum Mod's bin/win64 folder). Found next to the output game folder or in a default Steam Momentum Mod install if not given.")]
			public string VvisPath { get; set; }

			[Option("prefix", Required = false, HelpText = "Prefix for the converted BSP's file name.")]
			public string Prefix { get; set; }

			[Option("output", Required = false, HelpText = "Output game directory for converted BSP/materials.")]
			public string OutputDirectory { get; set; }

			[Option("maps", Required = false, Separator = ',', HelpText = "Convert only the named BSP(s) from a pk3 instead of every BSP it contains. Comma-separated map names without extension (e.g. --maps pgrocket,pgplasma). Case-insensitive.")]
			public IEnumerable<string> Maps { get; set; }

			[Option("offmodeents", Required = false, Default = "vq3", HelpText = "For maps with different cpm/vq3 entities, choose which entities to use when played in non-defrag modes (e.g. --offmodeents cpm).")]
			public string OffModeEntityFallback { get; set; }

			[Option("wads", Required = false, Separator = ',', HelpText = "GoldSrc only: comma-separated folders to search (recursively) for the WAD files the map takes its textures from and its sky images (gfx/env), e.g. your Half-Life install or a folder of community WADs. The input's own folder and a default Steam Half-Life install are always searched.")]
			public IEnumerable<string> WadDirs { get; set; }

			[Option("studiomdl", Required = false, HelpText = "GoldSrc only: path to the studiomdl.exe that compiles the models entities use (in Momentum Mod's bin/win64 folder). Found next to the output game folder or in a default Steam Momentum Mod install if not given.")]
			public string StudiomdlPath { get; set; }

			[Option("pointsample", Required = false, HelpText = "GoldSrc only: draw textures point sampled (unfiltered) and without mips, like GoldSrc with texture filtering turned off. For maps made to look pixelated that way.")]
			public bool PointSample { get; set; }

			[Option("gamma", Required = false, Default = 2.2f, HelpText = "GoldSrc only: the gamma video setting the map's lighting and textures are matched to. Half-Life's default is 2.2; older configs have 2.5.")]
			public float Gamma { get; set; }

			[Option("brightness", Required = false, Default = 0f, HelpText = "GoldSrc only: the brightness video setting the map's lighting is matched to, which brightens dark lighting. Half-Life's default is 0; older configs have 1.")]
			public float Brightness { get; set; }

			[Option("nooverbright", Required = false, HelpText = "GoldSrc only: match the map's lighting to GoldSrc without overbright lighting (gl_use_shaders 0 and gl_overbright 0). Half-Life's shaders always draw it, whatever gl_overbright says.")]
			public bool NoOverbright { get; set; }

			[Option("lightgamma", Required = false, Default = 2.5f, HelpText = "GoldSrc only: the lightgamma setting the map's lighting is matched to.")]
			public float LightGamma { get; set; }

			[Option("texgamma", Required = false, Default = 2f, HelpText = "GoldSrc only: the texgamma setting the map's textures are matched to.")]
			public float TexGamma { get; set; }

			[Option("goldsrchulls", Required = false, HelpText = "Copy the player clip hulls of this GoldSrc BSP into the input BSP(s) instead of converting them. For a Strata BSP recompiled from a converted map (e.g. decompiled, given new visuals and recompiled with VBSP), so GoldSrc-hull game modes collide exactly as in the GoldSrc map.")]
			public string GoldSrcHullSource { get; set; }

			[Value(0, MetaName = "input files", Required = true, HelpText = "Input Quake 3 BSP/PK3 or GoldSrc (Half-Life, CS 1.6) BSP/ZIP file(s) to be converted. Archives (.pk3/.zip) convert every BSP they contain. With --goldsrchulls, Strata BSP(s) to copy the clip hulls into.")]
			public IEnumerable<string> InputFiles { get; set; }
		}

		static void Main(string[] args)
		{
#if DEBUG
			//args = new string[]
			//{
			//	@"c:\users\tyler\documents\tools\source engine\bspconvert\dfwc2017-6.pk3",
			//	"--output", @"c:\users\tyler\documents\tools\source engine\bspconvert\output",
			//};
#endif

			var parser = new Parser(with =>
			{
				with.HelpWriter = null;
				with.CaseInsensitiveEnumValues = true;
			});
			var parserResult = parser.ParseArguments<Options>(args);
			parserResult
				.WithParsed(options => RunCommand(options))
				.WithNotParsed(errors => DisplayHelp(errors, parserResult));
		}

		static void RunCommand(Options options)
		{
			if (options.DisplacementPower < 2 || options.DisplacementPower > 4)
				throw new ArgumentOutOfRangeException("Displacement power must be between 2 and 4.");

			if (options.OutputDirectory == null)
				options.OutputDirectory = Path.GetDirectoryName(options.InputFiles.First());

			if (options.OffModeEntityFallback != "cpm" && options.OffModeEntityFallback != "vq3")
				throw new ArgumentOutOfRangeException("Default entity state must be either 'cpm' or 'vq3'.");

			if (options.Scale <= 0f)
				throw new ArgumentOutOfRangeException("Scale must be greater than 0.");

			if (options.Gamma <= 0f || options.LightGamma <= 0f || options.TexGamma <= 0f || options.Brightness < 0f)
				throw new ArgumentOutOfRangeException("Gamma, light gamma and texture gamma must be greater than 0, and brightness can't be negative.");

			if (options.Q3Gamma < Q3Brightness.MinGamma || options.Q3Gamma > Q3Brightness.MaxGamma || options.MapOverBrightBits < 0 || options.MapOverBrightBits > Q3Brightness.MaxMapOverBrightBits)
				throw new ArgumentOutOfRangeException($"Quake 3 gamma must be between {Q3Brightness.MinGamma} and {Q3Brightness.MaxGamma}, and map overbright bits between 0 and {Q3Brightness.MaxMapOverBrightBits}.");

			if (options.MinLight < 0 || options.MinLight > 255)
				throw new ArgumentOutOfRangeException("Minimum light must be between 0 and 255.");

			foreach (var inputEntry in options.InputFiles)
			{
				var converterOptions = new BSPConverterOptions()
				{
					noPak = options.NoPak,
					minDamageToRespawnPlayer = options.MinDamageToRespawnPlayer,
					ignoreZones = options.IgnoreZones,
					//oldBSP = options.OldBSP,
					compress = options.Compress,
					prefix = options.Prefix,
					inputFile = inputEntry,
					outputDir = options.OutputDirectory,
					mapFilter = options.Maps?.ToArray(),
					scale = options.Scale,
					goldSrcHullSource = options.GoldSrcHullSource,
					goldSrc = new GoldSrcConverterOptions()
					{
						wadDirs = options.WadDirs?.ToArray(),
						studiomdlPath = options.StudiomdlPath,
						pointSample = options.PointSample,
						brightness = new GoldSrcBrightness()
						{
							gamma = options.Gamma,
							brightness = options.Brightness,
							overbright = !options.NoOverbright,
							lightGamma = options.LightGamma,
							texGamma = options.TexGamma,
							minLight = options.MinLight
						}
					},
					q3 = new Q3ConverterOptions()
					{
						noToolDisplacements = options.NoToolDisplacements,
						patchesAsPrimitives = !options.PatchesAsDisplacements,
						DisplacementPower = options.DisplacementPower,
						lavaTriggers = options.LavaTriggers,
						useObbFog = options.UseObbFog,
						fogMinHeight = options.FogMinHeight,
						noFogOverlay = options.NoFogOverlay,
						offModeEntityFallback = options.OffModeEntityFallback,
						clampOverbright = options.ClampOverbright,
						brightness = new Q3Brightness()
						{
							gamma = options.Q3Gamma,
							mapOverBrightBits = options.MapOverBrightBits,
							minLight = options.MinLight
						},
						mod = options.Q3Mod,
						vis = options.Vis,
						vvisPath = options.VvisPath,
						flipbook = new FlipbookOptions()
						{
							enabled = !options.NoAnim,
							byteBudget = (long)(options.AnimBudgetMB * 1024 * 1024),
							maxResolution = options.AnimMaxRes,
							fps = options.AnimFps,
							maxFrames = options.AnimMaxFrames,
							alpha = options.AnimAlpha,
							autoAlpha = options.AnimAlpha >= 1f
						}
					}
				};
				var converter = new BSPConverter(converterOptions, new ConsoleLogger());
				converter.Convert();
			}
		}

		static void DisplayHelp(IEnumerable<Error> errors, ParserResult<Options> parserResult)
		{
			var informationalVersion = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
			var version = $"BSP Convert {informationalVersion}";
			if (errors.IsVersion())
			{
				Console.WriteLine(version);
				return;
			}
			
			var helpText = HelpText.AutoBuild(parserResult, h =>
			{
				h.AdditionalNewLineAfterOption = false;
				h.MaximumDisplayWidth = 400;
				h.Heading = version;
				h.Copyright = "";
				h.AddPostOptionsLine("EXAMPLE:\n  .\\BSPConv.exe \"C:\\Users\\<username>\\Documents\\BSPConvert\\nood-aDr.pk3\" --output \"C:\\Program Files (x86)\\Steam\\steamapps\\common\\Momentum Mod Playtest\\momentum\" --prefix \"df_\"");

				return HelpText.DefaultParsingErrorsHandler(parserResult, h);
			}, e => e);
			Console.WriteLine(helpText);
		}
	}
}
