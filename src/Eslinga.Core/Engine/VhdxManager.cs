using Eslinga.Core.Processes;

namespace Eslinga.Core.Engine;

public interface IVhdxManager
{
    Task CreateExpandableVhdxAsync(string vhdxPath, int maximumSizeGB, CancellationToken cancellationToken = default);
    Task InitializeAndFormatNewVhdxAsync(string distributionName, string vhdxPath, int maximumSizeGB, string label, CancellationToken cancellationToken = default);
    Task MountAndVerifyAsync(string distributionName, string vhdxPath, string label, string mountPoint, string dockerDataRoot, CancellationToken cancellationToken = default);
    Task UnmountAsync(string vhdxPath, CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages creation, attachment, ext4 formatting, label verification, and mounting of Docker's <c>data.vhdx</c>.
/// </summary>
public sealed class VhdxManager : IVhdxManager
{
    private readonly IWslManager _wsl;
    private readonly IProcessRunner _processRunner;
    private readonly TimeSpan _attachRetryDelay;

    public VhdxManager(
        IWslManager wsl,
        IProcessRunner processRunner,
        TimeSpan? attachRetryDelay = null)
    {
        _wsl = wsl ?? throw new ArgumentNullException(nameof(wsl));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _attachRetryDelay = attachRetryDelay ?? TimeSpan.FromSeconds(1);
    }

    public async Task CreateExpandableVhdxAsync(string vhdxPath, int maximumSizeGB, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vhdxPath);
        if (maximumSizeGB <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumSizeGB), "Maximum VHDX size must be positive.");
        }

        string fullPath = Path.GetFullPath(vhdxPath);
        if (File.Exists(fullPath))
        {
            return;
        }

        string? parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string scriptPath = Path.Combine(Path.GetTempPath(), $"bare-wsl-docker-{Guid.NewGuid():N}.txt");
        try
        {
            long maximumMB = (long)maximumSizeGB * 1024L;
            string diskpartScript = string.Join(Environment.NewLine,
                $"create vdisk file=\"{fullPath}\" maximum={maximumMB} type=expandable",
                $"select vdisk file=\"{fullPath}\"",
                "attach vdisk",
                "detach vdisk",
                "exit");

            await File.WriteAllTextAsync(scriptPath, diskpartScript, System.Text.Encoding.ASCII, cancellationToken)
                .ConfigureAwait(false);

            ProcessRunResult result = await _processRunner.RunAsync(new ProcessRunRequest
            {
                FileName = "diskpart.exe",
                Arguments = ["/s", scriptPath]
            }, cancellationToken).ConfigureAwait(false);

            if (!result.Succeeded || !File.Exists(fullPath))
            {
                string detail = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
                throw new InvalidOperationException($"DiskPart could not create the VHDX at '{fullPath}': {detail.Trim()}");
            }
        }
        finally
        {
            TryDeleteTempFile(scriptPath);
        }
    }

    public async Task InitializeAndFormatNewVhdxAsync(
        string distributionName,
        string vhdxPath,
        int maximumSizeGB,
        string label,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(vhdxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        string fullPath = Path.GetFullPath(vhdxPath);
        if (File.Exists(fullPath))
        {
            // Never overwrite or reformat an existing data disk.
            return;
        }

        string[] before = await ListBlockDevicesAsync(distributionName, cancellationToken).ConfigureAwait(false);

        await CreateExpandableVhdxAsync(fullPath, maximumSizeGB, cancellationToken).ConfigureAwait(false);

        ProcessRunResult attachResult = await _wsl.MountVhdxBareAsync(fullPath, cancellationToken).ConfigureAwait(false);
        if (!attachResult.Succeeded)
        {
            throw new InvalidOperationException($"Could not attach the new VHDX '{fullPath}': {attachResult.StandardError.Trim()}");
        }

        if (_attachRetryDelay > TimeSpan.Zero)
        {
            await Task.Delay(_attachRetryDelay, cancellationToken).ConfigureAwait(false);
        }

        string[] after = await ListBlockDevicesAsync(distributionName, cancellationToken).ConfigureAwait(false);
        HashSet<string> beforeSet = new(before, StringComparer.Ordinal);
        string[] newDevices = after.Where(device => !beforeSet.Contains(device)).ToArray();

        if (newDevices.Length != 1)
        {
            throw new InvalidOperationException(
                $"Could not unambiguously identify the new WSL disk for '{fullPath}'. Detected new devices: {string.Join(", ", newDevices)}");
        }

        string devicePath = $"/dev/{newDevices[0]}";
        string formatScript = $"set -eux\nmkfs.ext4 -F -L {WslManager.QuoteShellArg(label)} {WslManager.QuoteShellArg(devicePath)}";
        await _wsl.RunScriptAsync(distributionName, formatScript, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task MountAndVerifyAsync(
        string distributionName,
        string vhdxPath,
        string label,
        string mountPoint,
        string dockerDataRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distributionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(vhdxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(mountPoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(dockerDataRoot);

        string fullPath = Path.GetFullPath(vhdxPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"The Data VHDX does not exist at '{fullPath}'.", fullPath);
        }

        // Ensure the WSL distro is awake before probing blkid.
        await _wsl.RunCommandOutputAsync(distributionName, "true", allowFailure: false, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        string quotedLabel = WslManager.QuoteShellArg(label);
        string blkidCommand = $"blkid -L {quotedLabel} 2>/dev/null || true";
        string device = await _wsl.RunCommandOutputAsync(distributionName, blkidCommand, allowFailure: true, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(device))
        {
            ProcessRunResult mountResult = await _wsl.MountVhdxBareAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (!mountResult.Succeeded)
            {
                if (_attachRetryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_attachRetryDelay, cancellationToken).ConfigureAwait(false);
                }

                device = await _wsl.RunCommandOutputAsync(distributionName, blkidCommand, allowFailure: true, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(device))
                {
                    string reason = string.IsNullOrWhiteSpace(mountResult.StandardError)
                        ? mountResult.StandardOutput
                        : mountResult.StandardError;
                    throw new InvalidOperationException($"Could not attach '{fullPath}' in WSL: {reason.Trim()}");
                }
            }
        }

        string quotedMount = WslManager.QuoteShellArg(mountPoint);
        string quotedDataRoot = WslManager.QuoteShellArg(dockerDataRoot);
        string normalizedMountPrefix = WslManager.QuoteShellArg(mountPoint.TrimEnd('/') + "/");
        string normalizedDataRootProbe = WslManager.QuoteShellArg(dockerDataRoot.TrimEnd('/') + "/");

        string verifyScript = $"""
            set -eu
            device=$(blkid -L {quotedLabel} 2>/dev/null || true)
            if [ -z "$device" ]; then
              echo "No block device found with ext4 label {label}" >&2
              exit 1
            fi
            test -b "$device"
            mkdir -p {quotedMount}
            if ! mountpoint -q {quotedMount}; then
              mount "$device" {quotedMount}
            fi
            actual_source=$(findmnt -n -o SOURCE {quotedMount})
            if [ "$actual_source" != "$device" ]; then
              echo "Mount source mismatch at {mountPoint}: expected $device, got $actual_source" >&2
              exit 1
            fi
            actual_fstype=$(findmnt -n -o FSTYPE {quotedMount})
            if [ "$actual_fstype" != "ext4" ]; then
              echo "Filesystem type mismatch at {mountPoint}: expected ext4, got $actual_fstype" >&2
              exit 1
            fi
            case {normalizedDataRootProbe} in
              {normalizedMountPrefix}*) ;;
              *) echo "dockerDataRoot '{dockerDataRoot}' is outside mountPoint '{mountPoint}'" >&2; exit 1 ;;
            esac
            mkdir -p {quotedDataRoot}
            """;

        await _wsl.RunScriptAsync(distributionName, verifyScript, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task UnmountAsync(string vhdxPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(vhdxPath))
        {
            return;
        }

        await _wsl.UnmountVhdxAsync(Path.GetFullPath(vhdxPath), cancellationToken).ConfigureAwait(false);
    }

    private async Task<string[]> ListBlockDevicesAsync(string distributionName, CancellationToken cancellationToken)
    {
        string output = await _wsl.RunCommandOutputAsync(
            distributionName,
            "lsblk -dn -o NAME",
            allowFailure: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => !string.IsNullOrEmpty(line))
            .ToArray();
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
