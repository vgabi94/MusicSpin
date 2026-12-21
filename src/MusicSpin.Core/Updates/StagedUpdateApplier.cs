using System.Diagnostics;
using System.Globalization;
using System.Text;
using MusicSpin.Core.Hosting;

namespace MusicSpin.Core.Updates;

/// <summary>
/// Replaces a MusicSpin installation from a staged directory while preserving <c>.usrdata</c> and rolling back on
/// error, then launches the updated application. On Windows, replacement runs in a detached PowerShell helper after
/// the current process exits so locked executables and DLLs can be replaced cleanly.
/// </summary>
public static class StagedUpdateApplier
{
    public static void EnsureInstallDirectoryWritable(string installDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installDirectory);
        if (!Directory.Exists(installDirectory))
        {
            throw new UpdateException(UpdateFailureKind.InstallNotWritable,
                $"The installation folder '{installDirectory}' does not exist.");
        }

        var probe = Path.Combine(installDirectory, $".musicspin-update-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException or ArgumentException)
        {
            throw new UpdateException(UpdateFailureKind.InstallNotWritable,
                $"MusicSpin cannot update '{installDirectory}' because the folder is not writable. Download the release from GitHub instead.", ex);
        }
    }

    /// <summary>
    /// Replaces top-level entries in <paramref name="installDirectory"/> with those from <paramref name="extractedDirectory"/>,
    /// explicitly skipping <c>.usrdata</c>. Existing overwritten entries are backed up to <paramref name="backupDirectory"/>
    /// and restored automatically if any step fails.
    /// </summary>
    public static void ApplyInPlace(string extractedDirectory, string installDirectory, string backupDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extractedDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(installDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);

        Directory.CreateDirectory(backupDirectory);
        var entries = Directory.EnumerateFileSystemEntries(extractedDirectory)
            .Where(path => !Path.GetFileName(path).Equals(AppPaths.PortableDataFolderName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var applied = new List<(string Name, bool HadBackup, bool TargetIsDirectory)>();
        try
        {
            foreach (var sourcePath in entries)
            {
                var name = Path.GetFileName(sourcePath);
                var targetPath = Path.Combine(installDirectory, name);
                var backupPath = Path.Combine(backupDirectory, name);
                var sourceIsDir = Directory.Exists(sourcePath);
                var hadBackup = false;

                if (Directory.Exists(targetPath))
                {
                    MoveDirectory(targetPath, backupPath);
                    hadBackup = true;
                }
                else if (File.Exists(targetPath))
                {
                    MoveFile(targetPath, backupPath);
                    hadBackup = true;
                }

                applied.Add((name, hadBackup, sourceIsDir));

                if (sourceIsDir)
                {
                    CopyDirectory(sourcePath, targetPath);
                }
                else
                {
                    CopyFilePreservingMode(sourcePath, targetPath);
                }
            }
        }
        catch (Exception ex)
        {
            Rollback(installDirectory, backupDirectory, applied);
            throw new UpdateException(UpdateFailureKind.InstallFailed,
                $"Could not install the update: {ex.Message}", ex);
        }
    }

    /// <summary>Writes the Windows post-exit updater script and returns its full path inside <paramref name="stagingDirectory"/>.</summary>
    public static string WriteWindowsApplyScript(
        string stagingDirectory,
        string extractedDirectory,
        string installDirectory,
        string backupDirectory,
        int parentProcessId,
        string relaunchExecutable,
        string? explicitDataDirectory,
        string errorFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(extractedDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(installDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(relaunchExecutable);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorFilePath);

        var scriptPath = Path.Combine(stagingDirectory, "apply-update.ps1");
        var ps = BuildWindowsApplyScript(
            stagingDirectory,
            extractedDirectory,
            installDirectory,
            backupDirectory,
            parentProcessId,
            relaunchExecutable,
            explicitDataDirectory,
            errorFilePath);
        File.WriteAllText(scriptPath, ps, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return scriptPath;
    }

    internal static string BuildWindowsApplyScript(
        string stagingDirectory,
        string extractedDirectory,
        string installDirectory,
        string backupDirectory,
        int parentProcessId,
        string relaunchExecutable,
        string? explicitDataDirectory,
        string errorFilePath)
    {
        var dataArgLine = string.IsNullOrWhiteSpace(explicitDataDirectory)
            ? "$relaunchArgs = @()"
            : $"$relaunchArgs = @('--data-dir', {PsQuote(explicitDataDirectory)})";

        return $$"""
            $ErrorActionPreference = 'Stop'
            $parentPid = {{parentProcessId.ToString(CultureInfo.InvariantCulture)}}
            $stagingDir = {{PsQuote(stagingDirectory)}}
            $extractedDir = {{PsQuote(extractedDirectory)}}
            $installDir = {{PsQuote(installDirectory)}}
            $backupDir = {{PsQuote(backupDirectory)}}
            $relaunchExe = {{PsQuote(relaunchExecutable)}}
            $errorFile = {{PsQuote(errorFilePath)}}
            {{dataArgLine}}

            $deadline = [DateTime]::UtcNow.AddSeconds(20)
            while ([DateTime]::UtcNow -lt $deadline) {
                $proc = Get-Process -Id $parentPid -ErrorAction SilentlyContinue
                if (-not $proc) { break }
                Start-Sleep -Milliseconds 150
            }

            function Invoke-WithRetry([scriptblock]$Action) {
                $attempts = 0
                while ($true) {
                    try {
                        & $Action
                        return
                    } catch {
                        $attempts++
                        if ($attempts -ge 25) { throw }
                        Start-Sleep -Milliseconds 200
                    }
                }
            }

            New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
            $applied = New-Object System.Collections.Generic.List[object]

            try {
                $entries = Get-ChildItem -LiteralPath $extractedDir -Force | Where-Object { $_.Name -ine '.usrdata' }
                foreach ($entry in $entries) {
                    $name = $entry.Name
                    $targetPath = Join-Path $installDir $name
                    $backupPath = Join-Path $backupDir $name
                    $hadBackup = $false

                    if (Test-Path -LiteralPath $targetPath) {
                        Invoke-WithRetry { Move-Item -LiteralPath $targetPath -Destination $backupPath -Force }
                        $hadBackup = $true
                    }

                    $applied.Add([pscustomobject]@{ Name = $name; HadBackup = $hadBackup })

                    if ($entry.PSIsContainer) {
                        Invoke-WithRetry { Copy-Item -LiteralPath $entry.FullName -Destination $targetPath -Recurse -Force }
                    } else {
                        Invoke-WithRetry { Copy-Item -LiteralPath $entry.FullName -Destination $targetPath -Force }
                    }
                }

                if (Test-Path -LiteralPath $errorFile) {
                    Remove-Item -LiteralPath $errorFile -Force -ErrorAction SilentlyContinue
                }

                if ($relaunchArgs.Count -gt 0) {
                    Start-Process -FilePath $relaunchExe -ArgumentList $relaunchArgs -WorkingDirectory $installDir | Out-Null
                } else {
                    Start-Process -FilePath $relaunchExe -WorkingDirectory $installDir | Out-Null
                }

                Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
            } catch {
                $failureMessage = "MusicSpin couldn't finish installing the update: $($_.Exception.Message)"
                for ($i = $applied.Count - 1; $i -ge 0; $i--) {
                    $item = $applied[$i]
                    $targetPath = Join-Path $installDir $item.Name
                    $backupPath = Join-Path $backupDir $item.Name
                    try {
                        if (Test-Path -LiteralPath $targetPath) {
                            Remove-Item -LiteralPath $targetPath -Recurse -Force -ErrorAction SilentlyContinue
                        }
                        if ($item.HadBackup -and (Test-Path -LiteralPath $backupPath)) {
                            Move-Item -LiteralPath $backupPath -Destination $targetPath -Force -ErrorAction SilentlyContinue
                        }
                    } catch { }
                }

                try {
                    $errDir = Split-Path -Parent $errorFile
                    if ($errDir) { New-Item -ItemType Directory -Path $errDir -Force | Out-Null }
                    Set-Content -LiteralPath $errorFile -Value $failureMessage -Encoding UTF8
                } catch { }

                try {
                    if (Test-Path -LiteralPath $relaunchExe) {
                        if ($relaunchArgs.Count -gt 0) {
                            Start-Process -FilePath $relaunchExe -ArgumentList $relaunchArgs -WorkingDirectory $installDir | Out-Null
                        } else {
                            Start-Process -FilePath $relaunchExe -WorkingDirectory $installDir | Out-Null
                        }
                    }
                } catch { }

                Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
                exit 1
            }
            """;
    }

    public static void LaunchWindowsApplyHelper(string scriptPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptPath);
        var powershell = ResolveWindowsPowerShell();
        var psi = new ProcessStartInfo
        {
            FileName = powershell,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(scriptPath) ?? Path.GetTempPath(),
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);

        try
        {
            var process = Process.Start(psi)
                ?? throw new UpdateException(UpdateFailureKind.InstallFailed, "Could not start the update installer helper.");
            process.Dispose();
        }
        catch (UpdateException)
        {
            throw;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new UpdateException(UpdateFailureKind.InstallFailed, $"Could not start the update installer helper: {ex.Message}", ex);
        }
    }

    public static void LaunchUpdatedApplication(string installDirectory, string runtimeIdentifier, string? explicitDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);

        ProcessStartInfo psi;
        if (runtimeIdentifier.StartsWith("osx-", StringComparison.OrdinalIgnoreCase))
        {
            var bundle = Path.Combine(installDirectory, "MusicSpin.app");
            if (Directory.Exists(bundle))
            {
                psi = new ProcessStartInfo
                {
                    FileName = "/usr/bin/open",
                    UseShellExecute = false,
                    WorkingDirectory = installDirectory,
                };
                psi.ArgumentList.Add("-n");
                psi.ArgumentList.Add(bundle);
                if (!string.IsNullOrWhiteSpace(explicitDataDirectory))
                {
                    psi.ArgumentList.Add("--args");
                    psi.ArgumentList.Add("--data-dir");
                    psi.ArgumentList.Add(explicitDataDirectory);
                }
            }
            else
            {
                psi = DirectLaunch(UpdatePlatform.ExecutablePathInInstallDirectory(installDirectory, runtimeIdentifier), installDirectory, explicitDataDirectory);
            }
        }
        else
        {
            psi = DirectLaunch(UpdatePlatform.ExecutablePathInInstallDirectory(installDirectory, runtimeIdentifier), installDirectory, explicitDataDirectory);
        }

        try
        {
            var process = Process.Start(psi)
                ?? throw new UpdateException(UpdateFailureKind.InstallFailed, "Could not restart MusicSpin after installing the update.");
            process.Dispose();
        }
        catch (UpdateException)
        {
            throw;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new UpdateException(UpdateFailureKind.InstallFailed, $"Could not restart MusicSpin: {ex.Message}", ex);
        }
    }

    /// <summary>Reads and deletes any deferred post-exit update error left in the data folder by the Windows helper.</summary>
    public static string? ConsumeDeferredError(DataDirectory dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(dataDirectory);
        var path = Path.Combine(dataDirectory.Path, UpdatePlatform.UpdateErrorFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8).Trim();
            File.Delete(path);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ProcessStartInfo DirectLaunch(string executablePath, string installDirectory, string? explicitDataDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            WorkingDirectory = installDirectory,
        };
        if (!string.IsNullOrWhiteSpace(explicitDataDirectory))
        {
            psi.ArgumentList.Add("--data-dir");
            psi.ArgumentList.Add(explicitDataDirectory);
        }

        return psi;
    }

    private static string ResolveWindowsPowerShell()
    {
        var systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var builtIn = Path.Combine(systemDir, "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(builtIn) ? builtIn : "powershell.exe";
    }

    private static string PsQuote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static void Rollback(string installDirectory, string backupDirectory, List<(string Name, bool HadBackup, bool TargetIsDirectory)> applied)
    {
        for (var i = applied.Count - 1; i >= 0; i--)
        {
            var (name, hadBackup, _) = applied[i];
            var targetPath = Path.Combine(installDirectory, name);
            var backupPath = Path.Combine(backupDirectory, name);
            try
            {
                if (Directory.Exists(targetPath))
                {
                    Directory.Delete(targetPath, recursive: true);
                }
                else if (File.Exists(targetPath))
                {
                    File.Delete(targetPath);
                }

                if (hadBackup)
                {
                    if (Directory.Exists(backupPath))
                    {
                        MoveDirectory(backupPath, targetPath);
                    }
                    else if (File.Exists(backupPath))
                    {
                        MoveFile(backupPath, targetPath);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // best effort rollback
            }
        }
    }

    private static void MoveFile(string source, string destination)
    {
        try
        {
            File.Move(source, destination, overwrite: true);
        }
        catch (IOException)
        {
            CopyFilePreservingMode(source, destination);
            File.Delete(source);
        }
    }

    private static void MoveDirectory(string source, string destination)
    {
        try
        {
            Directory.Move(source, destination);
        }
        catch (IOException)
        {
            CopyDirectory(source, destination);
            Directory.Delete(source, recursive: true);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            CopyFilePreservingMode(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }

    private static void CopyFilePreservingMode(string source, string destination)
    {
        File.Copy(source, destination, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
        }
    }
}
