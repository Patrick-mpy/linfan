// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO.Compression;
using LinFan.App.Services;

namespace LinFan.App.Tests;

/// <summary>What leaves the computer in a diagnosis or a copied log names neither the user nor the computer.</summary>
public sealed class DiagnosisTests
{
    private static readonly DiagnosisRedactor Redactor = new("/home/anna", "anna", "anna-laptop");

    [Fact]
    public void TheHomeFolder_TheAccount_AndTheComputer_AreReplaced()
    {
        string text = Redactor.Redact(
            "Config /home/anna/.config/linfan/ui.json on anna-laptop, run by anna; /home/annabelle stays, so does Annapolis");

        Assert.Equal("Config ~/.config/linfan/ui.json on <host>, run by <user>; /home/annabelle stays, so does Annapolis", text);
    }

    [Fact]
    public void AWindowsHome_IsFoundWithEitherSeparator()
    {
        var redactor = new DiagnosisRedactor(@"C:\Users\Anna", "Anna", "DESKTOP-1");
        Assert.Equal(@"~\AppData\Roaming\LinFan and ~/AppData", redactor.Redact(@"C:\Users\Anna\AppData\Roaming\LinFan and C:/Users/Anna/AppData"));
    }

    [Fact]
    public void AJsonEscapedHome_AProfileFolderNamedOtherwise_AndTheLongHostName_AreReplacedToo()
    {
        var redactor = new DiagnosisRedactor(@"C:\Users\patri", ["patrick", "patri"], ["DESKTOP-1", "desktop-1.home.lan"]);

        Assert.Equal(@"""~\\AppData"" by <user> on <host>, <user>'s",
            redactor.Redact(@"""C:\\Users\\patri\\AppData"" by patrick on desktop-1.home.lan, patri's"));
    }

    [Fact]
    public void AShortName_IsLeftAlone()
    {
        var redactor = new DiagnosisRedactor(null, "fa", null);
        Assert.Equal("fan fa", redactor.Redact("fan fa"));
    }

    [Fact]
    public void TheBundle_HoldsEachPartRedacted_AndLeavesEmptyOnesOut()
    {
        using var zip = new MemoryStream();
        DiagnosisBundle.Write(zip, [new("info.txt", "user anna"), new("config.json", "")], Redactor);

        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        ZipArchiveEntry entry = Assert.Single(archive.Entries);
        Assert.Equal("info.txt", entry.FullName);
        using var reader = new StreamReader(entry.Open());
        Assert.Equal("user <user>", reader.ReadToEnd());
    }

    [Fact]
    public void ALongPart_KeepsItsEnd_FromAWholeLine()
    {
        string line = new string('x', 99) + "\n";
        string text = "first\n" + string.Concat(Enumerable.Repeat(line, DiagnosisBundle.MaxFileChars / line.Length + 10))
            + "last";
        using var zip = new MemoryStream();

        DiagnosisBundle.Write(zip, [new("service.log", text)], Redactor);

        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        using var reader = new StreamReader(Assert.Single(archive.Entries).Open());
        string[] lines = reader.ReadToEnd().Split('\n');
        Assert.Equal("… [truncated]", lines[0]);
        Assert.All(lines[1..^1], l => Assert.Equal(new string('x', 99), l)); // no piece of a line
        Assert.Equal("last", lines[^1]);
    }

    [Fact]
    public void AMissingFile_ReadsAsEmpty()
    {
        Assert.Equal("", DiagnosisBundle.ReadFile(Path.Combine(Path.GetTempPath(), $"linfan-none-{Guid.NewGuid():N}.log")));
    }
}
