using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace GalaxyWearable.Windows.Services;

/// <summary>
/// Ensures Ubuntu is available in WSL and checks/installs the official Samsung
/// Health app inside an already-running Android runtime exposed to that distro.
/// Samsung Health is installed through Google Play; this service never sideloads
/// an APK from an unverified mirror.
/// </summary>
internal sealed class WslSamsungHealthService
{
    private const string SamsungHealthPackage = "com.sec.android.app.shealth";
    private const string PlayStorePackage = "com.android.vending";
    private const string PlayStoreListing = "market://details?id=com.sec.android.app.shealth";
    private const int MinimumAndroidApi = 29; // Android 10; current Samsung Health requirement.

    private const string InspectionScript = """
        set +e
        PACKAGE="com.sec.android.app.shealth"
        STORE_PACKAGE="com.android.vending"

        emit_runtime() {
            local kind="$1"
            local device="$2"
            local api="$3"
            local health_path="$4"
            local store_path="$5"

            echo "GW_ANDROID_RUNTIME=1"
            echo "GW_ANDROID_KIND=$kind"
            echo "GW_ANDROID_DEVICE=$device"
            echo "GW_ANDROID_API=$api"
            echo "GW_HEALTH_FOUND=$([ -n "$health_path" ] && echo 1 || echo 0)"
            echo "GW_HEALTH_APK=$health_path"
            echo "GW_PLAY_STORE_FOUND=$([ -n "$store_path" ] && echo 1 || echo 0)"

            if [ -n "$health_path" ]; then
                echo "GW_COMPONENTS_BEGIN"
                if [ "$kind" = "adb" ]; then
                    adb -s "$device" shell cmd package query-content-providers --brief --components "$PACKAGE" 2>/dev/null
                    adb -s "$device" shell dumpsys package "$PACKAGE" 2>/dev/null \
                        | grep -E 'versionName=|versionCode=|Providers:|Receivers:|Services:|Activities:|Resolver Table:|exported=|com\.sec\.android\.app\.shealth[^ ]*' \
                        | head -n 160
                else
                    waydroid shell cmd package query-content-providers --brief --components "$PACKAGE" 2>/dev/null
                    waydroid shell dumpsys package "$PACKAGE" 2>/dev/null \
                        | grep -E 'versionName=|versionCode=|Providers:|Receivers:|Services:|Activities:|Resolver Table:|exported=|com\.sec\.android\.app\.shealth[^ ]*' \
                        | head -n 160
                fi
                echo "GW_COMPONENTS_END"
            fi
        }

        if command -v adb >/dev/null 2>&1; then
            adb start-server >/dev/null 2>&1
            selected_device=""
            selected_health=""
            selected_store=""
            selected_api=""
            while read -r serial; do
                [ -n "$serial" ] || continue
                health_path="$(adb -s "$serial" shell pm path "$PACKAGE" 2>/dev/null | tr -d '\r' | head -n 1)"
                store_path="$(adb -s "$serial" shell pm path "$STORE_PACKAGE" 2>/dev/null | tr -d '\r' | head -n 1)"
                api="$(adb -s "$serial" shell getprop ro.build.version.sdk 2>/dev/null | tr -d '\r' | tail -n 1)"
                if [ -n "$health_path" ]; then
                    selected_device="$serial"
                    selected_health="$health_path"
                    selected_store="$store_path"
                    selected_api="$api"
                    break
                fi
                if [ -z "$selected_device" ] || [ -n "$store_path" ]; then
                    selected_device="$serial"
                    selected_health="$health_path"
                    selected_store="$store_path"
                    selected_api="$api"
                fi
                [ -n "$store_path" ] && break
            done < <(adb devices | awk 'NR > 1 && $2 == "device" { print $1 }')

            if [ -n "$selected_device" ]; then
                emit_runtime "adb" "$selected_device" "$selected_api" "$selected_health" "$selected_store"
                exit 0
            fi
        fi

        if command -v waydroid >/dev/null 2>&1; then
            api="$(waydroid shell getprop ro.build.version.sdk 2>/dev/null | tr -d '\r' | tail -n 1)"
            if [ -n "$api" ]; then
                health_path="$(waydroid shell pm path "$PACKAGE" 2>/dev/null | tr -d '\r' | head -n 1)"
                store_path="$(waydroid shell pm path "$STORE_PACKAGE" 2>/dev/null | tr -d '\r' | head -n 1)"
                emit_runtime "waydroid" "waydroid" "$api" "$health_path" "$store_path"
                exit 0
            fi
        fi

        echo "GW_ANDROID_RUNTIME=0"
        echo "GW_HEALTH_FOUND=0"
        echo "GW_PLAY_STORE_FOUND=0"
        """;

    public async Task<WslSamsungHealthReport> EnsureSetupPrerequisitesAsync(
        Action<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Invoke("Checking Windows Subsystem for Linux and Ubuntu…");
        var distribution = await FindUbuntuDistributionAsync(cancellationToken);

        if (distribution is null)
        {
            progress?.Invoke("Ubuntu is missing. Requesting Windows permission to install WSL and Ubuntu…");
            try
            {
                await InstallUbuntuDistributionAsync(cancellationToken);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return new WslSamsungHealthReport(
                    false, false,
                    "Windows permission was declined. Ubuntu was not installed, and Bluetooth setup has not started.");
            }

            distribution = await FindUbuntuDistributionAsync(cancellationToken);
            if (distribution is null)
            {
                return new WslSamsungHealthReport(
                    false, false,
                    "The Ubuntu installation command completed, but Windows does not yet list an Ubuntu distribution. A Windows restart may be required. Restart Windows, then click Set up on this PC again.");
            }

            LaunchUbuntuFirstRun(distribution);
            return new WslSamsungHealthReport(
                false, false,
                $"Ubuntu ({distribution}) has been installed. Complete its first launch in the Ubuntu window by creating the Linux username and password. Then click Set up on this PC again. Bluetooth pairing has not started.");
        }

        progress?.Invoke($"Checking the Android runtime inside {distribution}…");
        var inspection = await InspectAndroidRuntimeAsync(distribution, cancellationToken);
        if (!inspection.AndroidRuntimeDetected)
        {
            return new WslSamsungHealthReport(
                false, false,
                $"Ubuntu ({distribution}) is installed, but no running Android runtime/device is available to it. Start the Android environment you configured for Ubuntu WSL, make sure it is visible through ADB or Waydroid, and click Set up on this PC again. Samsung Health cannot be installed until that Android runtime is online.");
        }

        if (inspection.SamsungHealthInstalled)
        {
            return new WslSamsungHealthReport(
                true, true,
                $"Ubuntu ({distribution}) and Samsung Health are ready. {inspection.Details}",
                ReadyForSetup: true);
        }

        if (inspection.AndroidApiLevel < MinimumAndroidApi)
        {
            return new WslSamsungHealthReport(
                true, false,
                $"Samsung Health is not installed, and the connected Android runtime reports API {inspection.AndroidApiLevel}. Samsung Health currently requires Android 10 (API 29) or later. Update the Android runtime, then retry. {inspection.Details}");
        }

        if (!inspection.PlayStoreAvailable)
        {
            return new WslSamsungHealthReport(
                true, false,
                "Samsung Health is missing and Google Play is not installed in the Android runtime. I cannot safely install it from an unofficial APK mirror. Add an official app store to this Android runtime, or install Samsung Health from Samsung/Google's official store there, then click Set up on this PC again. Bluetooth pairing has not started.");
        }

        progress?.Invoke("Samsung Health is missing. Opening its official Google Play listing inside the Android runtime…");
        await OpenPlayStoreListingAsync(distribution, inspection, cancellationToken);

        progress?.Invoke("Install Samsung Health in the Android window. Galaxy Wearable Windows is checking for the installation…");
        const int attempts = 100; // Up to five minutes for the user to confirm the Play Store installation.
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            inspection = await InspectAndroidRuntimeAsync(distribution, cancellationToken);

            if (inspection.SamsungHealthInstalled)
            {
                return new WslSamsungHealthReport(
                    true, true,
                    $"Samsung Health is installed and detected in Ubuntu ({distribution}). {inspection.Details}",
                    ReadyForSetup: true);
            }

            if (!inspection.AndroidRuntimeDetected)
            {
                return new WslSamsungHealthReport(
                    false, false,
                    "The Android runtime disconnected before Samsung Health finished installing. Reopen the Android runtime and click Set up on this PC again.");
            }

            if (attempt % 10 == 9)
                progress?.Invoke("Still waiting for Samsung Health to finish installing from Google Play…");
        }

        return new WslSamsungHealthReport(
            true, false,
            "The Google Play listing was opened, but Samsung Health was not detected yet. Finish installing it in the Android runtime, then click Set up on this PC again. Bluetooth pairing has not started.");
    }

    public async Task<WslSamsungHealthReport> InspectAsync(CancellationToken cancellationToken = default)
    {
        var distribution = await FindUbuntuDistributionAsync(cancellationToken);
        if (distribution is null)
        {
            return new WslSamsungHealthReport(
                false, false,
                "No Ubuntu distribution was found in WSL. Use Set up on this PC to install Ubuntu and prepare the Android environment.");
        }

        var inspection = await InspectAndroidRuntimeAsync(distribution, cancellationToken);
        return new WslSamsungHealthReport(
            inspection.AndroidRuntimeDetected,
            inspection.SamsungHealthInstalled,
            inspection.Details,
            ReadyForSetup: inspection.AndroidRuntimeDetected && inspection.SamsungHealthInstalled);
    }

    private static async Task<string?> FindUbuntuDistributionAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await RunProcessAsync(
                "wsl.exe",
                new[] { "--list", "--quiet" },
                timeout: TimeSpan.FromSeconds(30),
                cancellationToken);
            if (result.ExitCode != 0)
                return null;

            var distributions = result.StandardOutput
                .Replace("\0", string.Empty, StringComparison.Ordinal)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().TrimStart('*').Trim())
                .Where(line => line.Length > 0)
                .ToArray();

            return distributions.FirstOrDefault(name =>
                       string.Equals(name, "Ubuntu", StringComparison.OrdinalIgnoreCase))
                   ?? distributions.FirstOrDefault(name =>
                       name.StartsWith("Ubuntu-", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or TimeoutException)
        {
            return null;
        }
    }

    private static async Task InstallUbuntuDistributionAsync(CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "wsl.exe",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Normal
        };
        startInfo.ArgumentList.Add("--install");
        startInfo.ArgumentList.Add("--distribution");
        startInfo.ArgumentList.Add("Ubuntu");
        startInfo.ArgumentList.Add("--no-launch");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Windows did not start the WSL Ubuntu installer.");

        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"The WSL Ubuntu installer exited with code {process.ExitCode}. Windows may require a restart or an update before setup can continue.");
    }

    private static void LaunchUbuntuFirstRun(string distribution)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "wsl.exe",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Normal
        };
        startInfo.ArgumentList.Add("--distribution");
        startInfo.ArgumentList.Add(distribution);

        if (Process.Start(startInfo) is null)
            throw new InvalidOperationException("Windows installed Ubuntu but could not open its first-run setup window.");
    }

    private static async Task<RuntimeInspection> InspectAndroidRuntimeAsync(
        string distribution,
        CancellationToken cancellationToken)
    {
        var result = await RunWslScriptAsync(distribution, InspectionScript, cancellationToken);
        var found = ReadMarker(result.StandardOutput, "GW_HEALTH_FOUND") == "1";
        var runtimeDetected = ReadMarker(result.StandardOutput, "GW_ANDROID_RUNTIME") == "1";
        var playStoreAvailable = ReadMarker(result.StandardOutput, "GW_PLAY_STORE_FOUND") == "1";
        var apiLevel = int.TryParse(ReadMarker(result.StandardOutput, "GW_ANDROID_API"), out var parsedApi)
            ? parsedApi
            : 0;
        var runtime = ReadMarker(result.StandardOutput, "GW_ANDROID_KIND") ?? "Android";
        var device = ReadMarker(result.StandardOutput, "GW_ANDROID_DEVICE");
        var apkPath = ReadMarker(result.StandardOutput, "GW_HEALTH_APK");
        var components = ExtractSection(result.StandardOutput, "GW_COMPONENTS_BEGIN", "GW_COMPONENTS_END");

        if (found)
        {
            var details = new StringBuilder();
            details.Append($"Samsung Health is installed in Ubuntu ({distribution}).");
            details.AppendLine().Append($"Android runtime: {runtime}");
            if (!string.IsNullOrWhiteSpace(device))
                details.AppendLine().Append($"Android device: {device}");
            if (apiLevel > 0)
                details.AppendLine().Append($"Android API level: {apiLevel}");
            if (!string.IsNullOrWhiteSpace(apkPath))
                details.AppendLine().Append($"APK: {apkPath}");
            if (!string.IsNullOrWhiteSpace(components))
                details.AppendLine().AppendLine("Package and component inspection:").Append(components.Trim());
            details.AppendLine().AppendLine("Package detection confirms installation only. Fit3 records will not be marked as synced until a real Samsung Health write operation confirms persistence.");
            return new RuntimeInspection(true, true, playStoreAvailable, apiLevel, details.ToString());
        }

        if (runtimeDetected)
        {
            var storeText = playStoreAvailable
                ? "Google Play is available for an official installation."
                : "Google Play is not installed in this Android runtime.";
            return new RuntimeInspection(
                true,
                false,
                playStoreAvailable,
                apiLevel,
                $"An Android runtime is connected through {runtime} ({device}). Samsung Health is not installed. {storeText} Android API level: {apiLevel}.");
        }

        return new RuntimeInspection(
            false, false, false, 0,
            $"Ubuntu ({distribution}) is running, but no connected Android device/runtime was found through ADB or Waydroid.");
    }

    private static async Task OpenPlayStoreListingAsync(
        string distribution,
        RuntimeInspection inspection,
        CancellationToken cancellationToken)
    {
        var kind = inspection.Details.Contains("through adb", StringComparison.OrdinalIgnoreCase)
            ? "adb"
            : inspection.Details.Contains("through waydroid", StringComparison.OrdinalIgnoreCase)
                ? "waydroid"
                : null;

        // The runtime kind is also available in the most recent inspection markers.
        var lastInspection = await RunWslScriptAsync(distribution, InspectionScript, cancellationToken);
        kind = ReadMarker(lastInspection.StandardOutput, "GW_ANDROID_KIND") ?? kind;
        var device = ReadMarker(lastInspection.StandardOutput, "GW_ANDROID_DEVICE");

        string script;
        if (string.Equals(kind, "adb", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(device))
                throw new InvalidOperationException("The Android ADB device disappeared before Google Play could be opened.");
            script = $"adb -s {ShellQuote(device)} shell am start -a android.intent.action.VIEW -d {ShellQuote(PlayStoreListing)}";
        }
        else if (string.Equals(kind, "waydroid", StringComparison.OrdinalIgnoreCase))
        {
            script = $"waydroid shell am start -a android.intent.action.VIEW -d {ShellQuote(PlayStoreListing)}";
        }
        else
        {
            throw new InvalidOperationException("The connected Android runtime type could not be identified.");
        }

        var result = await RunWslScriptAsync(distribution, script, cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Could not open the official Google Play listing inside the Android runtime. " + result.StandardError.Trim());
    }

    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static async Task<CommandResult> RunWslScriptAsync(
        string distribution,
        string script,
        CancellationToken cancellationToken)
    {
        var arguments = new[]
        {
            "--distribution", distribution,
            "--exec", "bash", "-lc", script
        };
        return await RunProcessAsync(
            "wsl.exe",
            arguments,
            timeout: TimeSpan.FromSeconds(45),
            cancellationToken);
    }

    private static async Task<CommandResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException($"Windows could not start {fileName}.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{fileName} did not finish within {timeout.TotalSeconds:0} seconds.");
        }

        return new CommandResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string? ReadMarker(string output, string marker)
    {
        var prefix = marker + "=";
        return output.Split('\n')
            .Select(line => line.Trim().TrimEnd('\r'))
            .FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))
            ?[prefix.Length..];
    }

    private static string ExtractSection(string output, string startMarker, string endMarker)
    {
        var start = output.IndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0)
            return string.Empty;
        start += startMarker.Length;
        var end = output.IndexOf(endMarker, start, StringComparison.Ordinal);
        return end < 0 ? output[start..] : output[start..end];
    }

    private sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError);

    private sealed record RuntimeInspection(
        bool AndroidRuntimeDetected,
        bool SamsungHealthInstalled,
        bool PlayStoreAvailable,
        int AndroidApiLevel,
        string Details);

    internal sealed record WslSamsungHealthReport(
        bool AndroidRuntimeDetected,
        bool SamsungHealthInstalled,
        string Details,
        bool ReadyForSetup = false);
}
