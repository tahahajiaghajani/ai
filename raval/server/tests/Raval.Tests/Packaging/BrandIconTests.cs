using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace Raval.Tests.Packaging;

/// <summary>raval.exe and the installer carry the brand's mark: packaging/windows/raval.ico (made from branding/mark.svg
/// by branding/icons.py), which the server's project and the installer script name and which Windows, the C# compiler
/// and Inno Setup read — every size Windows shows, 16 to 256 px, in 32 bits.</summary>
public class BrandIconTests
{
    private static string Icon() => Path.Combine(EditionTests.PackagingDir(), "windows", "raval.ico");

    [Fact]
    public void The_server_project_and_the_installer_script_name_the_icon()
    {
        var packaging = EditionTests.PackagingDir();
        var project = Path.Combine(packaging, "..", "server", "src", "Raval.Server", "Raval.Server.csproj");
        var named = Regex.Match(File.ReadAllText(project), "<ApplicationIcon>([^<]+)</ApplicationIcon>");
        Assert.True(named.Success, "Raval.Server.csproj names no ApplicationIcon");
        var path = named.Groups[1].Value.Replace("$(MSBuildThisFileDirectory)", Path.GetDirectoryName(project) + Path.DirectorySeparatorChar);
        Assert.Equal(Path.GetFullPath(Icon()), Path.GetFullPath(path));
        // ISCC reads it from the script's own folder (SourceDir): build-installer.ps1 compiles the script where it is
        Assert.Matches(new Regex(@"^SetupIconFile=raval\.ico\r?$", RegexOptions.Multiline), File.ReadAllText(Path.Combine(packaging, "windows", "raval.iss")));
    }

    [Fact]
    public void The_icon_holds_every_size_windows_shows()
    {
        var bytes = File.ReadAllBytes(Icon());
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(bytes));          // reserved
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2))); // an icon, not a cursor
        int count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4));
        var sizes = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var entry = bytes.AsSpan(6 + 16 * i, 16);
            int width = entry[0] == 0 ? 256 : entry[0], height = entry[1] == 0 ? 256 : entry[1];
            Assert.Equal(width, height);
            Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(entry[4..]));  // planes
            Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(entry[6..])); // bits per pixel: colours with alpha
            var length = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
            var offset = BinaryPrimitives.ReadInt32LittleEndian(entry[12..]);
            Assert.InRange(offset, 6 + 16 * count, bytes.Length - length);
            var image = bytes.AsSpan(offset, length);
            if (image[..8].SequenceEqual(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }))
            {
                // PNG only for 256 px, as in Windows' own icons: the small ones stay bitmaps every reader takes
                Assert.Equal(256, width);
                Assert.Equal(width, BinaryPrimitives.ReadInt32BigEndian(image[16..])); // IHDR
                Assert.Equal(height, BinaryPrimitives.ReadInt32BigEndian(image[20..]));
            }
            else
            {
                Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(image));               // BITMAPINFOHEADER
                Assert.Equal(width, BinaryPrimitives.ReadInt32LittleEndian(image[4..]));
                Assert.Equal(2 * height, BinaryPrimitives.ReadInt32LittleEndian(image[8..]));  // the colours, then the mask
                Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(image[14..]));
                Assert.Equal(40 + width * height * 4 + (width + 31) / 32 * 4 * height, length);
            }
            sizes.Add(width);
        }
        Assert.Equal([16, 24, 32, 48, 64, 128, 256], sizes.Order().ToArray());
    }
}
