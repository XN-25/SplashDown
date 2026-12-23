using System.Buffers.Binary;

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
}
