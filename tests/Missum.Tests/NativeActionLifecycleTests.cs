using System.Diagnostics;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Missum.Tests;

public sealed class NativeActionLifecycleTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task PdfRendererCancellationAndTimeoutWaitForActualProcessTermination(bool cancelCaller, bool scientificPublication)
    {
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 60" })
            start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        Assert.True(process.Start());
        try
        {
            using var cancellation = new CancellationTokenSource();
            var wait = DocumentPdfExporter.WaitForExportExitAsync(process,
                cancelCaller ? DocumentPdfExporter.MaximumExportDuration(scientificPublication, false, 0)
                    : TimeSpan.FromMilliseconds(50), cancellation.Token);
            if (cancelCaller)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
            }
            else await Assert.ThrowsAsync<TimeoutException>(() => wait);
            Assert.True(process.HasExited);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [Theory]
    [InlineData(512)]
    [InlineData(2 * 1024 * 1024)]
    public async Task ScientificPublicationWaitsForNaturalRendererExitWithoutADeadline(long sourceLength)
    {
        var duration = DocumentPdfExporter.MaximumExportDuration(scientificPublication: true, chatTranscript: false, sourceLength);
        Assert.Equal(Timeout.InfiniteTimeSpan, duration);
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Milliseconds 500; exit 23" })
            start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        Assert.True(process.Start());
        try
        {
            await DocumentPdfExporter.WaitForExportExitAsync(process, duration).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(process.HasExited);
            Assert.Equal(23, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }
}
