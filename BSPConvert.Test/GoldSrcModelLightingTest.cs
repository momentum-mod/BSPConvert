using BSPConvert.Lib;
using BSPConvert.Lib.GoldSrc;
using LibBSP;
using System.Numerics;

namespace BSPConvert.Test
{
	public class GoldSrcModelLightingTest
	{
		private const int HeaderSize = 4 + 15 * 8;
		private const byte FloorLight = 100;

		private string bspPath = "";

		[SetUp]
		public void SetUp()
		{
			bspPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".bsp");
		}

		[TearDown]
		public void TearDown()
		{
			File.Delete(bspPath);
		}

		[Test]
		public void ModelLitFromInsideSolidGetsItsOwnLight()
		{
			var gs = ReadFloorMap();
			var sourceBsp = CreateSourceBsp();

			// Its origin is above the floor, and the solid below it has its lighting origin
			var model = new GoldSrcModelLighting.ModelEntity(new Vector3(0f, 0f, 10f), new Vector3(0f, 0f, -20f), false);
			new GoldSrcModelLighting(gs, sourceBsp, new[] { 0, 1 }, new GoldSrcBrightness(), new[] { model }).Convert();

			var index = sourceBsp.LeafAmbientIndices[2];
			Assert.That(index.AmbientSampleCount, Is.EqualTo(1));

			var up = sourceBsp.LeafAmbientLighting[(int)index.FirstAmbientSample].GetColor(4);
			Assert.That(up.R, Is.GreaterThan(0));
		}

		// Leaf 0 is the shared solid leaf, 1 is above the floor, and 2 is the solid region below it
		private static BSP CreateSourceBsp()
		{
			var builder = new SourceBspBuilder("test", false, "");
			var bsp = builder.Bsp;
			builder.SetLumpVersion(Leaf.GetIndexForLump(bsp.MapType), 2);
			builder.SetLumpVersion(Node.GetIndexForLump(bsp.MapType), 1);
			foreach (var (mins, maxs) in new[]
			{
				(Vector3.Zero, Vector3.Zero),
				(new Vector3(-64f, -64f, 0f), new Vector3(64f, 64f, 64f)),
				(new Vector3(-64f, -64f, -64f), new Vector3(64f, 64f, 0f))
			})
			{
				bsp.Leaves.Add(new Leaf(new byte[Leaf.GetStructLength(bsp.MapType)], bsp.Leaves) { Minimums = mins, Maximums = maxs });
			}

			bsp.Nodes.Add(new Node(new byte[Node.GetStructLength(bsp.MapType)], bsp.Nodes) { Child1Index = -2, Child2Index = -3 });
			return bsp;
		}

		// A 128 unit floor at z = 0 with solid below it
		private GoldSrcBsp ReadFloorMap()
		{
			var lumps = new byte[15][];
			Array.Fill(lumps, Array.Empty<byte>());
			lumps[GoldSrcBsp.LUMP_ENTITIES] = "{\n\"classname\" \"worldspawn\"\n}\n\0"u8.ToArray();
			lumps[GoldSrcBsp.LUMP_PLANES] = Write(w => { WriteFloats(w, 0f, 0f, 1f, 0f); w.Write(GoldSrcBsp.PLANE_Z); });
			lumps[GoldSrcBsp.LUMP_VERTICES] = Write(w => WriteFloats(w, -64f, -64f, 0f, -64f, 64f, 0f, 64f, 64f, 0f, 64f, -64f, 0f));
			lumps[GoldSrcBsp.LUMP_EDGES] = Write(w => WriteShorts(w, 0, 1, 1, 2, 2, 3, 3, 0));
			lumps[GoldSrcBsp.LUMP_SURFEDGES] = Write(w => WriteInts(w, 0, 1, 2, 3));
			lumps[GoldSrcBsp.LUMP_TEXINFO] = Write(w => { WriteFloats(w, 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f); WriteInts(w, 0, 0); });
			lumps[GoldSrcBsp.LUMP_FACES] = Write(w =>
			{
				WriteShorts(w, 0, 0);
				w.Write(0);
				WriteShorts(w, 4, 0);
				w.Write(new byte[] { 0, 255, 255, 255 });
				w.Write(0);
			});
			lumps[GoldSrcBsp.LUMP_LIGHTING] = Enumerable.Repeat(FloorLight, 9 * 9 * 3).ToArray();
			lumps[GoldSrcBsp.LUMP_NODES] = Write(w => { w.Write(0); WriteShorts(w, -2, -1, -64, -64, -64, 64, 64, 64, 0, 1); });
			lumps[GoldSrcBsp.LUMP_LEAVES] = Write(w =>
			{
				WriteInts(w, GoldSrcBsp.CONTENTS_SOLID, -1);
				WriteShorts(w, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
				WriteInts(w, GoldSrcBsp.CONTENTS_EMPTY, -1);
				WriteShorts(w, -64, -64, 0, 64, 64, 64, 0, 0, 0, 0);
			});
			lumps[GoldSrcBsp.LUMP_MODELS] = Write(w => { WriteFloats(w, -64f, -64f, -64f, 64f, 64f, 64f, 0f, 0f, 0f); WriteInts(w, 0, 0, 0, 0, 1, 0, 1); });

			File.WriteAllBytes(bspPath, Write(w =>
			{
				w.Write(30);
				var offset = HeaderSize;
				foreach (var lump in lumps)
				{
					WriteInts(w, offset, lump.Length);
					offset += lump.Length;
				}
				foreach (var lump in lumps)
					w.Write(lump);
			}));

			return GoldSrcBsp.Read(new BSP(new FileInfo(bspPath)));
		}

		private static byte[] Write(Action<BinaryWriter> write)
		{
			using var stream = new MemoryStream();
			using var writer = new BinaryWriter(stream);
			write(writer);
			return stream.ToArray();
		}

		private static void WriteFloats(BinaryWriter writer, params float[] values) => Array.ForEach(values, writer.Write);

		private static void WriteInts(BinaryWriter writer, params int[] values) => Array.ForEach(values, writer.Write);

		private static void WriteShorts(BinaryWriter writer, params short[] values) => Array.ForEach(values, writer.Write);
	}
}
