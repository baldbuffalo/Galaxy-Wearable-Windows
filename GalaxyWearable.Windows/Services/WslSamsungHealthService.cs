using System.Diagnostics;
using System.Text;

namespace GalaxyWearable.Windows.Services;

/// <summary>
/// Inspects the Samsung Health APK in the user's existing Ubuntu WSL Android
/// runtime. This deliberately does not install another APK or use a health SDK.
/// </summary>
internal sealed class WslSamsungHealthService
{
    private const string SamsungHealthPackage = "com.sec.android.app.shealth";

    private const string InspectionScript = """
        set +e
        PACKAGE="com.sec.android.app.shealth"

        inspect_with_adb() {
            local serial="$1"
            local apk_path
            apk_path="$(adb -s "$serial" shell pm path "$PACKAGE" 2>/dev/null | tr -d '\r' | head -n 1)"
            [ -n "$apk_path" ] || return 1

            echo "GW_HEALTH_FOUND=1"
            echo "GW_HEALTH_RUNTIME=adb"
            echo "GW_HEALTH_DEVICE=$serial"
            echo "GW_HEALTH_APK=$apk_path"
            echo "GW_COMPONENTS_BEGIN"
            adb -s "$serial" shell cmd package query-content-providers --brief --components "$PACKAGE" 2>/dev/null
            adb -s "$serial" shell dumpsys package "$PACKAGE" 2>/dev/null \
                | grep -E 'versionName=|versionCode=|Providers:|Receivers:|Services:|Activities:|Resolver Table:|exported=|com\.sec\.android\.app\.shealth[^ ]*' \
                | head -n 160
            echo "GW_COMPONENTS_END"
            return 0
        }

        if command -v adb >/dev/null 2>&1; then
            adb start-server >/dev/null 2>&1
            while read -r serial; do
                [ -n "$serial" ] || continue
                if inspect_with_adb "$serial"; then
                    exit 0
                fi
            done < <(adb devices | awk 'NR > 1 && $2 == "device" { print $1 }')
        fi

        if command -v waydroid >/dev/null 2>&1; then
            apk_path="$(waydroid shell pm path "$PACKAGE" 2>/dev/null | tr -d '\r' | head -n 1)"
            if [ -n "$apk_path" ]; then
                echo "GW_HEALTH_FOUND=1"
                echo "GW_HEALTH_RUNTIME=waydroid"
                echo "GW_HEALTH_DEVICE=waydroid"
                echo "GW_HEALTH_APK=$apk_path"
                echo "GW_COMPONENTS_BEGIN"
                waydroid shell cmd package query-content-providers --brief --components "$PACKAGE" 2>/dev/null
                waydroid shell dumpsys package "$PACKAGE" 2>/dev/null \
                    | grep -E 'versionName=|versionCode=|Providers:|Receivers:|Services:|Activities:|Resolver Table:|exported=|com\.sec\.android\.app\.shealth[^ ]*' \
                    | head -n 160
                echo "GW_COMPONENTS_END"
                exit 0
            fi
        fi

        if command -v adb >/dev/null 2>&1 || command -v waydroid >/dev/null 2>&1; then
            echo "GW_ANDROID_RUNTIME=1"
        else
            echo "GW_ANDROID_RUNTIME=0"
        fi
        echo "GW_HEALTH_FOUND=0"
        """;

    public async Task<WslSamsungHealthReport> InspectAsync(CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "wsl.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("--exec");
        startInfo.ArgumentList.Add("bash");
        startInfo.ArgumentList.Add("-lc");
        startInfo.ArgumentList.Add(InspectionScript);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException("Windows could not start Ubuntu WSL.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));

        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("Ubuntu WSL did not finish checking its Android runtime within 35 seconds.");
        }

        var output = await stdoutTask;
        var error = await stderrTask;
        var found = ReadMarker(output, "GW_HEALTH_FOUND") == "1";
        var runtimeDetected = ReadMarker(output, "GW_ANDROID_RUNTIME") == "1" || found;
        var runtime = ReadMarker(output, "GW_HEALTH_RUNTIME") ?? "Ubuntu WSL";
        var device = ReadMarker(output, "GW_HEALTH_DEVICE");
        var apkPath = ReadMarker(output, "GW_HEALTH_APK");

        if (found)
        {
            var components = ExtractSection(output, "GW_COMPONENTS_BEGIN", "GW_COMPONENTS_END");
            var details = new StringBuilder();
            details.Append("Samsung Health is installed in the WSL Android runtime.");
            details.AppendLine();
            details.Append($"Runtime: {runtime}");
            if (!string.IsNullOrWhiteSpace(device))
                details.AppendLine().Append($"Android device: {device}");
            if (!string.IsNullOrWhiteSpace(apkPath))
                details.AppendLine().Append($"APK: {apkPath}");
            if (!string.IsNullOrWhiteSpace(components))
                details.AppendLine().AppendLine("Package and component inspection:").Append(components.Trim());
            details.AppendLine().AppendLine("This is package inspection only. The app will not mark Fit3 records as synced until a real Samsung Health write operation is identified and verified.");
            return new WslSamsungHealthReport(true, true, details.ToString());
        }

        if (runtimeDetected)
        {
            return new WslSamsungHealthReport(
                true,
                false,
                "An Android command interface was found in Ubuntu WSL, but com.sec.android.app.shealth is not installed or no Android device is currently online. " +
                "Install/open the Samsung Health APK in that existing runtime, then check again.");
        }

        var diagnostic = string.IsNullOrWhiteSpace(error) ? string.Empty : $" WSL details: {error.Trim()}";
        return new WslSamsungHealthReport(
            false,
            false,
            "Could not find an ADB-connected Android device or a Waydroid shell in the default Ubuntu WSL distribution." + diagnostic);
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
}

internal sealed record WslSamsungHealthReport(
    bool AndroidRuntimeDetected,
    bool SamsungHealthInstalled,
    string Details);
