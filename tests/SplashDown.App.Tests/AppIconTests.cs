using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace SplashDown.App.Tests;

public class AppIconTests
{
    [Fact]
    public void AppIcon_AssetExists_AndHasValidIcoHeader()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "rocket.ico");
        Assert.True(File.Exists(iconPath), $"Missing icon asset at {iconPath}");

        var bytes = File.ReadAllBytes(iconPath);
        Assert.True(bytes.Length > 6, "Icon file is too small.");
        Assert.Equal(new byte[] { 0x00, 0x00, 0x01, 0x00 }, bytes[..4]);

        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4, 2));
        Assert.Equal(6, count);
        Assert.True(bytes.Length >= 6 + (count * 16), "Icon directory is truncated.");

        var expectedDims = new byte[] { 16, 32, 48, 64, 128, 0 };
        for (var index = 0; index < count; index++)
        {
            var entry = bytes.AsSpan(6 + (index * 16), 16);
            Assert.Equal(expectedDims[index], entry[0]);
            Assert.Equal(expectedDims[index], entry[1]);
            Assert.Equal(0, entry[2]);
            Assert.Equal(0, entry[3]);
            Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(4, 2)));
            Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(6, 2)));

            var size = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(8, 4));
            var offset = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(12, 4));
            Assert.True(size > 24, $"Frame {index} is too small.");
            Assert.True(offset >= 6 + (count * 16), $"Frame {index} offset overlaps directory.");
            Assert.True(offset + size <= bytes.Length, $"Frame {index} exceeds file length.");

            var frame = bytes.AsSpan(offset, size);
            Assert.Equal(
                new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A },
                frame[..8].ToArray());

            // PNG IHDR width/height match the directory entry (0 means 256).
            var expectedSize = expectedDims[index] == 0 ? 256 : expectedDims[index];
            var width = BinaryPrimitives.ReadInt32BigEndian(frame.Slice(16, 4));
            var height = BinaryPrimitives.ReadInt32BigEndian(frame.Slice(20, 4));
            Assert.Equal(expectedSize, width);
            Assert.Equal(expectedSize, height);
        }
    }

    [Fact]
    public void AppIcon_LargestFrame_HasTransparentSquircleCorners()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "rocket.ico");
        var bytes = File.ReadAllBytes(iconPath);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4, 2));
        Assert.True(count >= 4, "Expected at least four icon frames.");

        var largestIndex = 0;
        var largestSize = 0;
        for (var index = 0; index < count; index++)
        {
            var entry = bytes.AsSpan(6 + (index * 16), 16);
            var size = entry[0] == 0 ? 256 : entry[0];
            if (size > largestSize)
            {
                largestSize = size;
                largestIndex = index;
            }
        }

        var entryBytes = bytes.AsSpan(6 + (largestIndex * 16), 16);
        var frameSize = BinaryPrimitives.ReadInt32LittleEndian(entryBytes.Slice(8, 4));
        var frameOffset = BinaryPrimitives.ReadInt32LittleEndian(entryBytes.Slice(12, 4));
        var png = bytes.AsSpan(frameOffset, frameSize).ToArray();

        var decoded = DecodePng(png);
        Assert.Equal(largestSize, decoded.Width);
        Assert.Equal(largestSize, decoded.Height);

        byte AlphaAt(int x, int y)
        {
            return decoded.Rgba[((y * decoded.Width) + x) * 4 + 3];
        }

        var last = decoded.Width - 1;
        Assert.Equal(0, AlphaAt(0, 0));
        Assert.Equal(0, AlphaAt(last, 0));
        Assert.Equal(0, AlphaAt(0, last));
        Assert.Equal(0, AlphaAt(last, last));
        Assert.Equal(255, AlphaAt(decoded.Width / 2, decoded.Height / 2));
    }

    private static (int Width, int Height, byte[] Rgba) DecodePng(byte[] png)
    {
        var width = 0;
        var height = 0;
        byte bitDepth = 0;
        byte colorType = 0;
        byte interlace = 0;
        using var idat = new MemoryStream();

        var position = 8;
        while (position + 8 <= png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(position, 4));
            var type = Encoding.ASCII.GetString(png, position + 4, 4);
            var data = png.AsSpan(position + 8, length);
            if (type == "IHDR")
            {
                width = BinaryPrimitives.ReadInt32BigEndian(data[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(4, 4));
                bitDepth = data[8];
                colorType = data[9];
                interlace = data[12];
            }
            else if (type == "IDAT")
            {
                idat.Write(data);
            }
            else if (type == "IEND")
            {
                break;
            }

            position += length + 12;
        }

        Assert.Equal(8, bitDepth);
        Assert.Equal(6, colorType);
        Assert.Equal(0, interlace);

        idat.Position = 0;
        using var inflater = new ZLibStream(idat, CompressionMode.Decompress);
        using var decompressed = new MemoryStream();
        inflater.CopyTo(decompressed);
        var raw = decompressed.ToArray();

        const int channels = 4;
        var stride = width * channels;
        Assert.Equal((stride + 1) * height, raw.Length);

        var pixels = new byte[width * height * channels];
        var previous = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * (stride + 1);
            var filter = raw[rowStart];
            var current = new byte[stride];
            for (var x = 0; x < stride; x++)
            {
                var left = x >= channels ? current[x - channels] : 0;
                var up = previous[x];
                var upLeft = x >= channels ? previous[x - channels] : 0;
                var filtered = raw[rowStart + 1 + x];
                var value = filter switch
                {
                    0 => filtered,
                    1 => filtered + left,
                    2 => filtered + up,
                    3 => filtered + ((left + up) >> 1),
                    4 => filtered + Paeth(left, up, upLeft),
                    _ => throw new InvalidOperationException($"Unsupported PNG filter {filter}.")
                };
                current[x] = (byte)value;
            }

            Buffer.BlockCopy(current, 0, pixels, y * stride, stride);
            previous = current;
        }

        return (width, height, pixels);
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var estimate = left + up - upLeft;
        var distanceLeft = Math.Abs(estimate - left);
        var distanceUp = Math.Abs(estimate - up);
        var distanceUpLeft = Math.Abs(estimate - upLeft);
        if (distanceLeft <= distanceUp && distanceLeft <= distanceUpLeft)
        {
            return left;
        }

        return distanceUp <= distanceUpLeft ? up : upLeft;
    }
}
