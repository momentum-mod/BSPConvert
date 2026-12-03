using BSPConvert.Lib.GoldSrc;
using System.Buffers.Binary;

namespace BSPConvert.Test
{
	public class GoldSrcDecalTest
	{
		private const int Size = 16;

		// Half-Life's {BLOOD1: a white-to-black palette ramp, then the decal color
		private static MipTexture CreateGradientDecal(byte red, byte green, byte blue)
		{
			const int mip0 = MipTexture.HeaderSize;
			const int mip1 = mip0 + Size * Size;
			const int mip2 = mip1 + Size * Size / 4;
			const int mip3 = mip2 + Size * Size / 16;
			const int palette = mip3 + Size * Size / 64 + 2;
			var data = new byte[palette + MipTexture.PaletteSize];
			BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), Size);
			BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(20), Size);
			BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24), mip0);
			BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(28), mip1);
			BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(32), mip2);
			BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(36), mip3);
			for (var i = 0; i < Size * Size; i++)
				data[mip0 + i] = (byte)i;
			for (var i = 0; i < 255; i++)
				data.AsSpan(palette + i * 3, 3).Fill((byte)(255 - i));
			data[palette + 255 * 3] = red;
			data[palette + 255 * 3 + 1] = green;
			data[palette + 255 * 3 + 2] = blue;

			return MipTexture.Read(data)!;
		}

		[Test]
		public void GradientDecalBlendsOverMidGreyLikeGoldSrc()
		{
			var brightness = new GoldSrcBrightness();
			var converter = new GoldSrcMaterialConverter(Path.GetTempPath(), brightness);
			var pixels = converter.DecodeGradientDecal(CreateGradientDecal(22, 0, 0));

			var red = brightness.TexGammaTable[22];
			Assert.That(pixels.AsSpan(0, 3).ToArray(), Is.EqualTo(new[] { red, (byte)0, (byte)0 }));

			// Brightness in gamma space
			var surface = red / 255f * 0.2126f;
			var background = 0.5f;
			for (var index = 0; index < 256; index++)
			{
				var goldSrcAlpha = index / 255f;
				var alpha = pixels[index * 4 + 3] / 255f;
				var goldSrc = MathF.Pow(goldSrcAlpha * surface + (1f - goldSrcAlpha) * background, 2.2f);
				var linear = alpha * MathF.Pow(surface, 2.2f) + (1f - alpha) * MathF.Pow(background, 2.2f);
				Assert.That(linear, Is.EqualTo(goldSrc).Within(0.001f), $"index {index}");
			}

			Assert.That(pixels[3], Is.Zero);
			Assert.That(pixels[255 * 4 + 3], Is.EqualTo(255));
			// Half its index is about three quarters opaque in linear space
			Assert.That(pixels[128 * 4 + 3], Is.GreaterThan(180));
		}
	}
}
