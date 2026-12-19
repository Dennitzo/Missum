using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Missum.App.Services;

public sealed partial class MissumAiStackLifecycleService
{
    /// <summary>Exit code 3: the container was given a GPU but CUDA finds none.</summary>
    private const string GpuProbe =
        "import ctypes,sys\ntry:\n    cuda=ctypes.CDLL('libcuda.so.1')\nexcept OSError:\n    sys.exit(3)\nsys.exit(0 if cuda.cuInit(0)==0 else 3)";
    private const int GpuLostExitCode = 3;
    internal const string GpuProblemStackInUse = "stack-in-use";
    internal const string GpuProblemOtherDistributions = "other-distributions";
    internal const string GpuProblemRestartFailed = "restart-failed";
    internal const string GpuProblemStillLost = "still-lost";

    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<DockerCommandResult>> _runWsl;
    private int _gpuChecked;

    /// <summary>
    /// Why the speech and image workers have no graphics card although they were given one; null while
    /// they have one or nothing is known. One of the GpuProblem constants.
    /// </summary>
    public string? GpuProblem { get; private set; }

    /// <summary>
    /// Docker Desktop's Linux VM loses the graphics cards when Windows resets the display adapter while the VM runs;
    /// every GPU worker then fails until that VM is restarted. Once per Missum start this is checked, and repaired
    /// when Missum itself just started the stack (so nobody is using it) and Docker is the only user of the VM.
    /// </summary>
    private async Task RecoverLostGpuOnceAsync(string endpoint, bool stackWasStopped, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _gpuChecked, 1) != 0) return;
        var containers = await ReadContainersAsync(endpoint, includeRunners: false, cancellationToken).ConfigureAwait(false);
        if (!await IsGpuLostAsync(endpoint, containers, cancellationToken).ConfigureAwait(false))
        {
            GpuProblem = null;
            return;
        }
        if (!stackWasStopped)
        {
            GpuProblem = GpuProblemStackInUse;
            return;
        }
        if (!await OnlyDockerUsesTheVmAsync(cancellationToken).ConfigureAwait(false))
        {
            GpuProblem = GpuProblemOtherDistributions;
            return;
        }

        var running = containers.Where(static container => container.IsCompose && container.Running)
            .OrderByDescending(static container => ServiceOrder(container.Service)).Select(static container => container.Id).ToArray();
        if (running.Length > 0)
            _ = await DockerAsync(endpoint, ["stop", "--time", "15", .. running], cancellationToken).ConfigureAwait(false);
        var stopped = await _run(["desktop", "stop"], cancellationToken).ConfigureAwait(false);
        var shutDown = stopped.ExitCode == 0
            && (await _runWsl(["--shutdown"], cancellationToken).ConfigureAwait(false)).ExitCode == 0;
        // Also after a failed attempt: the stack must run again, with or without its graphics cards.
        await EnsureDockerDaemonAsync(endpoint, cancellationToken).ConfigureAwait(false);
        containers = await ReadContainersAsync(endpoint, includeRunners: false, cancellationToken).ConfigureAwait(false);
        await StartStoppedContainersAsync(endpoint, containers, cancellationToken).ConfigureAwait(false);
        containers = await ReadContainersAsync(endpoint, includeRunners: false, cancellationToken).ConfigureAwait(false);
        GpuProblem = !shutDown ? GpuProblemRestartFailed
            : await IsGpuLostAsync(endpoint, containers, cancellationToken).ConfigureAwait(false) ? GpuProblemStillLost : null;
    }

    private async Task<bool> IsGpuLostAsync(string endpoint, IReadOnlyList<StackContainer> containers, CancellationToken cancellationToken)
    {
        var worker = containers.Where(static container => container.IsCompose && container.Running
                && container.Service == "speech" && RequestsGpu(container.Details))
            .FirstOrDefault();
        if (worker is null) return false;
        // The worker's own device choice must not hide a card from this question.
        var probe = await DockerAsync(endpoint,
            ["exec", worker.Id, "env", "-u", "CUDA_VISIBLE_DEVICES", "python", "-c", GpuProbe], cancellationToken).ConfigureAwait(false);
        return probe.ExitCode == GpuLostExitCode;
    }

    private static bool RequestsGpu(JsonElement details) =>
        details.TryGetProperty("HostConfig", out var host) && host.ValueKind == JsonValueKind.Object
        && host.TryGetProperty("DeviceRequests", out var requests) && requests.ValueKind == JsonValueKind.Array
        && requests.GetArrayLength() > 0;

    /// <summary>Restarting the VM ends every Linux distribution in it; other people's sessions are left alone.</summary>
    private async Task<bool> OnlyDockerUsesTheVmAsync(CancellationToken cancellationToken)
    {
        var result = await _runWsl(["--list", "--running", "--quiet"], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0) return false;
        var names = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return names.Length > 0 && names.All(static name => name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<DockerCommandResult> RunWslAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.Unicode, StandardErrorEncoding = Encoding.Unicode,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return new(1, string.Empty, string.Empty);
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                if (cancellationToken.IsCancellationRequested) throw;
                return new(1, string.Empty, "timeout");
            }
            return new(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (Win32Exception) { return new(1, string.Empty, string.Empty); }
    }
}
