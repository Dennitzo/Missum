using Missum.App.Services;
using Microsoft.Extensions.Logging.Abstractions;
using UglyToad.PdfPig;
using Xunit.Abstractions;

namespace Missum.Tests;

public sealed class DocumentPdfExportTests(ITestOutputHelper output)
{
    [Fact]
    public void ExportErrorKeepsTheWrappedHumanDiagnosticInsteadOfPowerShellMetadata()
    {
        const string error = "\r\nDie PDF wurde nicht erzeugt, weil 1 mathematische Ausdrücke\r\n"
            + "nicht KaTeX-kompatibel sind.\r\nIn C:\\Assets\\export-document.ps1:440 Zeichen:9\r\n"
            + "+ throw ...\r\n+ CategoryInfo : OperationStopped\r\n"
            + "+ FullyQualifiedErrorId : Die PDF wurde nicht erzeugt\r\n   .\r\n";

        Assert.Equal("Die PDF wurde nicht erzeugt, weil 1 mathematische Ausdrücke nicht KaTeX-kompatibel sind.",
            DocumentPdfExporter.ExportErrorDetail(error));
    }

    [Theory]
    [InlineData("Microsoft Edge hat keine PDF-Datei erzeugt.\nAt C:\\Assets\\export-document.ps1:444 char:9\n+ throw ...",
        "Microsoft Edge hat keine PDF-Datei erzeugt.")]
    [InlineData("Das Ziel ist schreibgeschützt.\n\nWeitere PowerShell-Metadaten.", "Das Ziel ist schreibgeschützt.")]
    [InlineData("  \r\n  ", null)]
    public void ExportErrorReportsOnlyTheActualDiagnostic(string text, string? expected)
    {
        Assert.Equal(expected, DocumentPdfExporter.ExportErrorDetail(text));
    }

    [Fact]
    public void ExportErrorBoundsTheDiagnosticLength()
    {
        Assert.Equal(4096, DocumentPdfExporter.ExportErrorDetail(new string('x', 8192))!.Length);
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task GeomagneticMatrixPublicationRendersWithoutRewritingItsTeXSource()
    {
        if (Environment.GetEnvironmentVariable("MISSUM_NATIVE_PDF_EXPORT_LIVE") != "1") return;
        await using var environment = await TestEnvironment.CreateAsync();
        var source = Path.Combine(environment.Directory, "GeomagneticMatrix.md");
        const string markdown = """
            # GEOMAGNETICMATRIXCHECK

            ## Reduziertes Modell

            ### 3.3 Reduzierte α-Ω-Gleichungen

            $$\frac{d}{dt}\begin{pmatrix}B_p\\B_\phi\end{pmatrix} = \begin{pmatrix}-\eta_p & \alpha\\\omega_\Omega & -\eta_\phi\end{pmatrix}\begin{pmatrix}B_p\\B_\phi\end{pmatrix} \tag{3.9}$$
            """;
        await File.WriteAllTextAsync(source, markdown);
        using var renderer = new DocumentPdfExporter(NullLogger<DocumentPdfExporter>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        var target = await renderer.EnsureCurrentAsync(source, sourceChanged: true,
            scientificPublication: true, cancellationToken: deadline.Token);

        Assert.NotNull(target);
        using var pdf = PdfDocument.Open(target);
        var content = string.Join('\n', pdf.GetPages().Select(page => page.Text));
        Assert.Contains("GEOMAGNETICMATRIXCHECK", content, StringComparison.Ordinal);
        Assert.Contains("(3.9)", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\\begin", content, StringComparison.Ordinal);
        Assert.Equal(markdown, await File.ReadAllTextAsync(source, deadline.Token));

        var published = await File.ReadAllBytesAsync(target, deadline.Token);
        await File.WriteAllTextAsync(source, markdown + "\n\n$$\\MissumUnknownCommand{1}$$", deadline.Token);
        var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.EnsureCurrentAsync(
            source, sourceChanged: true, scientificPublication: true, cancellationToken: deadline.Token));
        Assert.Contains("3.3 Reduzierte α-Ω-Gleichungen", invalid.Message, StringComparison.Ordinal);
        Assert.Contains("mathematische Ausdrücke", invalid.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', invalid.Message);
        Assert.Contains("Undefined control sequence", invalid.Message, StringComparison.Ordinal);
        Assert.Equal(published, await File.ReadAllBytesAsync(target, deadline.Token));
        output.WriteLine($"Geomagnetic matrix PDF: {pdf.NumberOfPages} page(s), {published.Length} bytes; invalid math preserves the prior PDF and reports the real parser error.");
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task DocumentExportPublishesLongPathsAtomicallyAndReportsTheActualFailure()
    {
        if (Environment.GetEnvironmentVariable("MISSUM_NATIVE_PDF_EXPORT_LIVE") != "1") return;
        await using var environment = await TestEnvironment.CreateAsync();
        var directory = environment.Directory;
        while (directory.Length < 280)
            directory = Path.Combine(directory, "publication-" + new string('p', 32));
        Directory.CreateDirectory(directory);
        var source = Path.Combine(directory, "Publikation.md");
        var target = Path.ChangeExtension(source, ".pdf");
        await File.WriteAllTextAsync(source, "# LONGPATHPDFMARKER\n\nDie Gleichung lautet $x^2 + y^2 = z^2$.\n");
        await File.WriteAllTextAsync(target, "Previously published PDF must be replaced atomically.");
        using var renderer = new DocumentPdfExporter(NullLogger<DocumentPdfExporter>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        Assert.Equal(target, await renderer.EnsureCurrentAsync(source, sourceChanged: true,
            scientificPublication: true, cancellationToken: deadline.Token));
        var published = await File.ReadAllBytesAsync(target, deadline.Token);
        using (var pdf = PdfDocument.Open(published))
            Assert.Contains("LONGPATHPDFMARKER", string.Join('\n', pdf.GetPages().Select(page => page.Text)), StringComparison.Ordinal);
        Assert.True(target.Length > 260);

        await File.WriteAllTextAsync(source, "# Invalid mathematics\n\n$$\\MissumUnknownCommand{1}$$\n", deadline.Token);
        var mathFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.EnsureCurrentAsync(
            source, sourceChanged: true, scientificPublication: true, cancellationToken: deadline.Token));
        Assert.Contains("KaTeX", mathFailure.Message, StringComparison.Ordinal);
        Assert.Equal(published, await File.ReadAllBytesAsync(target, deadline.Token));
        Assert.Empty(Directory.EnumerateFiles(directory, ".*.tmp.pdf"));
        Assert.Empty(Directory.EnumerateFiles(directory, ".*.bak.pdf"));

        // A filesystem publish error after valid mathematics is not a KaTeX error.
        var blockedSource = Path.Combine(directory, "blocked.md");
        Directory.CreateDirectory(Path.ChangeExtension(blockedSource, ".pdf"));
        await File.WriteAllTextAsync(blockedSource, "# Valid mathematics\n\n$x = 1$\n", deadline.Token);
        var publishFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.EnsureCurrentAsync(
            blockedSource, sourceChanged: true, scientificPublication: true, cancellationToken: deadline.Token));
        Assert.DoesNotContain("KaTeX", publishFailure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(published, await File.ReadAllBytesAsync(target, deadline.Token));
        Assert.Empty(Directory.EnumerateFiles(directory, ".*.tmp.pdf"));
        Assert.Empty(Directory.EnumerateFiles(directory, ".*.bak.pdf"));
        output.WriteLine($"Long-path PDF: {target.Length} characters, {published.Length} bytes; failed math and filesystem publication preserved the prior PDF.");
    }
}
