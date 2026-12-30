using Takestead.Core;
using Xunit;

namespace Takestead.Tests;

public sealed class SmallThingsTests
{
    [Theory]
    [InlineData(10, 190, @"D:\Takestead")]            // the disk with Videos is nearly full
    [InlineData(10, 15, @"C:\Users\me\Videos")]       // the other one is hardly better
    [InlineData(80, 900, @"C:\Users\me\Videos")]      // enough room, so the usual place
    public void The_first_folder_is_where_there_is_room(double c, double d, string expected) =>
        Assert.Equal(expected, Folders.Suggest(@"C:\Users\me\Videos", [(@"C:\", c), (@"D:\", d)]));

    [Fact]
    public void The_portable_version_keeps_its_settings_in_its_own_folder()
    {
        string folder = Directory.CreateTempSubdirectory("Takestead test").FullName;
        try
        {
            Assert.EndsWith(@"\AppData\Roaming\Takestead\settings.json", SettingsFile.PathFor(folder));
            File.WriteAllText(Path.Combine(folder, "portable.txt"), "");
            Assert.Equal(Path.Combine(folder, "settings.json"), SettingsFile.PathFor(folder));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory] // brightness and colour as cameras send them, and the colour they stand for
    [InlineData(235, 128, 128, true, false, 255, 255, 255)]
    [InlineData(16, 128, 128, true, false, 0, 0, 0)]
    [InlineData(63, 102, 240, true, false, 255, 0, 0)]
    [InlineData(82, 90, 240, false, false, 255, 0, 0)]
    [InlineData(29, 255, 107, false, true, 0, 0, 255)]
    public void Camera_colours_are_right(byte y, byte u, byte v, bool hd, bool full, int red, int green, int blue)
    {
        byte[] picture = [.. Enumerable.Repeat(y, 8 * 4), .. Enumerable.Repeat(new[] { u, v }, 8).SelectMany(p => p)];
        byte[] small = Nv12.ToBgr(picture, 8, 4, 4, 2, hd, full);
        Assert.Equal(4 * 2 * 4, small.Length);
        for (int i = 0; i < small.Length; i += 4)
        {
            Assert.InRange(small[i], blue - 4, blue + 4);
            Assert.InRange(small[i + 1], green - 4, green + 4);
            Assert.InRange(small[i + 2], red - 4, red + 4);
        }
    }
}
