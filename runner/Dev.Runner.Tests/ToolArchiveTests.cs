using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Dev.Runner.Tools;

namespace Dev.Runner.Tests;

/// <summary>The archive rules of the tools updater: nothing is written outside the folder, never through a link.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class ToolArchiveTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("runner-archive-").FullName;
    string Dest => Path.Combine(_root, "unpack");

    public void Dispose() => Directory.Delete(_root, true);

    static TarEntry File_(string name, string content) =>
        new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) };

    static TarEntry Link(TarEntryType type, string name, string target) => new PaxTarEntry(type, name) { LinkName = target };

    string Pack(params TarEntry[] entries)
    {
        var f = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".tgz");
        using (var gz = new GZipStream(File.Create(f), CompressionLevel.Fastest))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax))
            foreach (var e in entries) tar.WriteEntry(e);
        return f;
    }

    [Fact]
    public void A_chained_link_cannot_lead_a_write_outside()
    {
        // "q" points to the folder itself (inside), "q/.." would then be the folder above it; "p/x" must not be written there
        var f = Pack(Link(TarEntryType.SymbolicLink, "q", "."), Link(TarEntryType.SymbolicLink, "p", "q/.."), File_("p/evil", "x"));
        Assert.Throws<ToolException>(() => ToolArchive.ExtractTarGz(f, Dest, 0));
        Assert.False(File.Exists(Path.Combine(_root, "evil")));

        // a link inside, then a file below it: refused, as the write would go through the link
        var g = Pack(Link(TarEntryType.SymbolicLink, "d", "."), File_("d/f", "x"));
        Assert.Throws<ToolException>(() => ToolArchive.ExtractTarGz(g, Path.Combine(_root, "second"), 0));
    }

    [Fact]
    public void A_link_inside_the_folder_is_written()
    {
        var f = Pack(File_("bin/tool", "x"), Link(TarEntryType.SymbolicLink, "bin/alias", "tool"), Link(TarEntryType.SymbolicLink, "bin/up", "../bin/tool"));
        ToolArchive.ExtractTarGz(f, Dest, 0);
        Assert.Equal("tool", new FileInfo(Path.Combine(Dest, "bin", "alias")).LinkTarget);
    }

    [Fact]
    public void A_hard_link_is_copied_from_its_target_in_the_folder()
    {
        var f = Pack(File_("top/bin/tool", "hello"), Link(TarEntryType.HardLink, "top/bin/copy", "top/bin/tool"));
        ToolArchive.ExtractTarGz(f, Dest, 1);
        var copy = Path.Combine(Dest, "bin", "copy");
        Assert.Equal("hello", File.ReadAllText(copy));
        Assert.Null(new FileInfo(copy).LinkTarget);
    }

    [Fact]
    public void A_hard_link_to_a_missing_or_outside_file_fails()
    {
        Assert.Throws<ToolException>(() => ToolArchive.ExtractTarGz(Pack(Link(TarEntryType.HardLink, "a", "nothing")), Dest, 0));
        Assert.Throws<ToolException>(() => ToolArchive.ExtractTarGz(Pack(Link(TarEntryType.HardLink, "a", "../outside")), Dest, 0));
        Assert.Throws<ToolException>(() => ToolArchive.ExtractTarGz(Pack(Link(TarEntryType.HardLink, "a", "/etc/passwd")), Dest, 0));
    }

    [Theory]
    [InlineData(TarEntryType.Fifo)]
    [InlineData(TarEntryType.CharacterDevice)]
    [InlineData(TarEntryType.BlockDevice)]
    public void An_entry_of_an_unknown_kind_fails(TarEntryType type)
    {
        var f = Pack(new PaxTarEntry(type, "dev"));
        var e = Assert.Throws<ToolException>(() => ToolArchive.ExtractTarGz(f, Dest, 0));
        Assert.Contains("not allowed", e.Message);
    }
}
