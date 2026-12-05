using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Windows.ApplicationModel;

namespace VictusControlCenter.App.Services;

public sealed record AppUpdateInfo(
    Version CurrentVersion,
    Version? LatestVersion,
    string TagName,
    string ReleaseName,
    string ReleaseUrl,
    string ReleaseNotes,
    DateTimeOffset? PublishedAt,
    string? BundleDownloadUrl,
    string? BundleFileName,
    long? BundleSizeBytes,
    string? ChecksumsDownloadUrl,
    bool IsUpdateAvailable,
    bool NoReleasesPublished = false,
    string? ErrorMessage = null);

/// <summary>
/// Checks GitHub Releases for newer VICTUS Control Center builds, verifies SHA-256 checksums,
/// extracts the release bundle, and launches Install.ps1 with UAC elevation.
/// </summary>
public sealed class AppUpdateService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/furkan-o/VICTUS-Control-Center/releases/latest";
    public const string ReleasesListApiUrl = "https://api.github.com/repos/furkan-o/VICTUS-Control-Center/releases?per_page=5";
    public const string ReleasesPageUrl = "https://github.com/furkan-o/VICTUS-Control-Center/releases";

    private static readonly string[] AllowedDownloadHosts =
    [
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    ];

    private static readonly HttpClient ApiHttp = CreateHttpClient(TimeSpan.FromSeconds(15));
    private static readonly HttpClient DownloadHttp = CreateHttpClient(TimeSpan.FromMinutes(10));

    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly object _stateLock = new();
    private bool _backgroundCheckStarted;
    private AppUpdateInfo? _latestResult;

    public event Action<AppUpdateInfo?>? UpdateStateChanged;

    public AppUpdateInfo? LatestResult
    {
        get
        {
            lock (_stateLock)
            {
                return _latestResult;
            }
        }
    }

    public static Version GetCurrentVersion()
    {
        try
        {
            PackageVersion pv = Package.Current.Id.Version;
            return new Version(pv.Major, pv.Minor, pv.Build, pv.Revision);
        }
        catch
        {
            // Fall back to assembly version when running unpackaged during development.
        }

        Version? asmVer = typeof(AppUpdateService).Assembly.GetName().Version;
        if (asmVer is null)
        {
            return new Version(1, 4, 8, 1);
        }

        return new Version(
            Math.Max(0, asmVer.Major),
            Math.Max(0, asmVer.Minor),
            Math.Max(0, asmVer.Build),
            Math.Max(0, asmVer.Revision));
    }

    public static bool TryParseReleaseVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        string clean = tag.Trim().TrimStart('v', 'V');
        int dashIdx = clean.IndexOf('-');
        if (dashIdx >= 0)
        {
            clean = clean[..dashIdx];
        }

        string[] parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length > 4)
        {
            return false;
        }

        int[] nums = [0, 0, 0, 0];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out int n) || n < 0)
            {
                return false;
            }
            nums[i] = n;
        }

        version = new Version(nums[0], nums[1], nums[2], nums[3]);
        return true;
    }

    public void StartBackgroundCheck()
    {
        lock (_stateLock)
        {
            if (_backgroundCheckStarted)
            {
                return;
            }
            _backgroundCheckStarted = true;
        }

        if (!AppServiceLocator.Preferences.AutoCheckUpdates)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(5000).ConfigureAwait(false);
                if (AppServiceLocator.Preferences.AutoCheckUpdates)
                {
                    await CheckForUpdatesAsync(silent: true).ConfigureAwait(false);
                }
            }
            catch
            {
                // Startup check is strictly best-effort.
            }
        });
    }

    public async Task<AppUpdateInfo> CheckForUpdatesAsync(bool silent = false, CancellationToken ct = default)
    {
        await _checkGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Version current = GetCurrentVersion();
            try
            {
                using HttpRequestMessage req = new(HttpMethod.Get, LatestReleaseApiUrl);
                req.Headers.UserAgent.Clear();
                req.Headers.UserAgent.Add(new ProductInfoHeaderValue("VICTUS-Control-Center", current.ToString(4)));
                req.Headers.Accept.Clear();
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

                using HttpResponseMessage resp = await ApiHttp.SendAsync(req, ct).ConfigureAwait(false);
                JsonDocument? doc = null;
                try
                {
                    JsonElement root;
                    if (resp.StatusCode == HttpStatusCode.NotFound)
                    {
                        JsonDocument? fallbackDoc = await TryFetchFirstNonDraftReleaseAsync(current, ct).ConfigureAwait(false);
                        if (fallbackDoc is null)
                        {
                            var noRel = new AppUpdateInfo(
                                CurrentVersion: current,
                                LatestVersion: null,
                                TagName: string.Empty,
                                ReleaseName: string.Empty,
                                ReleaseUrl: ReleasesPageUrl,
                                ReleaseNotes: string.Empty,
                                PublishedAt: null,
                                BundleDownloadUrl: null,
                                BundleFileName: null,
                                BundleSizeBytes: null,
                                ChecksumsDownloadUrl: null,
                                IsUpdateAvailable: false,
                                NoReleasesPublished: true,
                                ErrorMessage: null);
                            SetLatestResult(noRel);
                            return noRel;
                        }

                        doc = fallbackDoc;
                        root = FindFirstNonDraftReleaseElement(doc.RootElement);
                    }
                    else
                    {
                        resp.EnsureSuccessStatusCode();
                        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                        doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                        root = doc.RootElement;
                    }

                    string tagName = GetStringProp(root, "tag_name");
                    string releaseName = GetStringProp(root, "name");
                    string htmlUrl = GetStringProp(root, "html_url");
                    if (string.IsNullOrWhiteSpace(htmlUrl))
                    {
                        htmlUrl = ReleasesPageUrl;
                    }
                    string body = GetStringProp(root, "body");
                    DateTimeOffset? publishedAt = root.TryGetProperty("published_at", out JsonElement pubEl) &&
                                                  pubEl.ValueKind == JsonValueKind.String &&
                                                  DateTimeOffset.TryParse(pubEl.GetString(), out DateTimeOffset dto)
                        ? dto
                        : null;

                    Version? latestVer = TryParseReleaseVersion(tagName, out Version parsed) ? parsed : null;
                    bool isNewer = latestVer is not null && latestVer > current;

                    string? bundleUrl = null;
                    string? bundleName = null;
                    long? bundleSize = null;
                    string? checksumsUrl = null;
                    string? fallbackZipUrl = null;
                    string? fallbackZipName = null;
                    long? fallbackZipSize = null;

                    if (root.TryGetProperty("assets", out JsonElement assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement asset in assetsEl.EnumerateArray())
                        {
                            string name = GetStringProp(asset, "name");
                            string dlUrl = GetStringProp(asset, "browser_download_url");
                            long? size = asset.TryGetProperty("size", out JsonElement sEl) && sEl.TryGetInt64(out long sVal)
                                ? sVal
                                : null;

                            if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                            {
                                checksumsUrl = dlUrl;
                            }
                            else if (name.StartsWith("VICTUS-Control-Center-", StringComparison.OrdinalIgnoreCase) &&
                                     name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            {
                                bundleUrl = dlUrl;
                                bundleName = name;
                                bundleSize = size;
                            }
                            else if (fallbackZipUrl is null && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            {
                                fallbackZipUrl = dlUrl;
                                fallbackZipName = name;
                                fallbackZipSize = size;
                            }
                        }
                    }

                    bundleUrl ??= fallbackZipUrl;
                    bundleName ??= fallbackZipName;
                    bundleSize ??= fallbackZipSize;

                    var info = new AppUpdateInfo(
                        CurrentVersion: current,
                        LatestVersion: latestVer,
                        TagName: tagName,
                        ReleaseName: string.IsNullOrWhiteSpace(releaseName) ? tagName : releaseName,
                        ReleaseUrl: htmlUrl,
                        ReleaseNotes: body,
                        PublishedAt: publishedAt,
                        BundleDownloadUrl: bundleUrl,
                        BundleFileName: bundleName,
                        BundleSizeBytes: bundleSize,
                        ChecksumsDownloadUrl: checksumsUrl,
                        IsUpdateAvailable: isNewer,
                        NoReleasesPublished: false,
                        ErrorMessage: null);

                    SetLatestResult(info);
                    return info;
                }
                finally
                {
                    doc?.Dispose();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var failed = new AppUpdateInfo(
                    CurrentVersion: current,
                    LatestVersion: null,
                    TagName: string.Empty,
                    ReleaseName: string.Empty,
                    ReleaseUrl: ReleasesPageUrl,
                    ReleaseNotes: string.Empty,
                    PublishedAt: null,
                    BundleDownloadUrl: null,
                    BundleFileName: null,
                    BundleSizeBytes: null,
                    ChecksumsDownloadUrl: null,
                    IsUpdateAvailable: false,
                    NoReleasesPublished: false,
                    ErrorMessage: ex.Message);

                if (!silent)
                {
                    SetLatestResult(failed);
                }

                return failed;
            }
        }
        finally
        {
            _checkGate.Release();
        }
    }

    public async Task<(bool Launched, bool Cancelled, string? Error)> DownloadAndLaunchInstallerAsync(
        AppUpdateInfo info,
        IProgress<(double Percent, string Detail)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.BundleDownloadUrl) || string.IsNullOrWhiteSpace(info.BundleFileName))
        {
            return (false, false, "Release bundle (.zip) asset is missing from this GitHub Release.");
        }

        if (!IsAllowedHttpsGitHubUri(info.BundleDownloadUrl, out Uri? bundleUri))
        {
            return (false, false, $"Blocked download from untrusted host: {info.BundleDownloadUrl}");
        }

        string safeTag = SanitizePathSegment(string.IsNullOrWhiteSpace(info.TagName) ? "latest" : info.TagName);
        string safeZipName = SanitizePathSegment(info.BundleFileName);
        if (!safeZipName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            safeZipName += ".zip";
        }

        string updateDir = Path.Combine(GetUpdateStagingRoot(), safeTag);
        string zipPath = Path.Combine(updateDir, safeZipName);
        string partPath = zipPath + ".part";
        string extractDir = Path.Combine(updateDir, "x");

        try
        {
            Directory.CreateDirectory(updateDir);
            TryDeleteFile(partPath);
            TryDeleteDirectory(extractDir);

            // 1. Download release zip with streaming progress (0..85%)
            progress?.Report((0, "0 MB"));
            using (HttpRequestMessage req = new(HttpMethod.Get, bundleUri))
            {
                req.Headers.UserAgent.Clear();
                req.Headers.UserAgent.Add(new ProductInfoHeaderValue("VICTUS-Control-Center", info.CurrentVersion.ToString(4)));

                using HttpResponseMessage resp = await DownloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long totalBytes = resp.Content.Headers.ContentLength ?? info.BundleSizeBytes ?? 0;
                await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (FileStream dst = new(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    byte[] buffer = new byte[81920];
                    long downloaded = 0;
                    int read;
                    long lastReportTick = 0;

                    while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        downloaded += read;

                        long nowTick = Environment.TickCount64;
                        if (nowTick - lastReportTick >= 100 || (totalBytes > 0 && downloaded >= totalBytes))
                        {
                            lastReportTick = nowTick;
                            double pct = totalBytes > 0
                                ? Math.Clamp((double)downloaded / totalBytes * 85.0, 0, 85.0)
                                : 25.0;
                            string sizeDetail = totalBytes > 0
                                ? $"{downloaded / (1024.0 * 1024.0):0.0} / {totalBytes / (1024.0 * 1024.0):0.0} MB"
                                : $"{downloaded / (1024.0 * 1024.0):0.0} MB";
                            progress?.Report((pct, sizeDetail));
                        }
                    }
                }
            }

            if (File.Exists(zipPath))
            {
                File.Delete(zipPath);
            }
            File.Move(partPath, zipPath);

            // 2. Verify SHA-256 against SHA256SUMS.txt if present on release (85..90%)
            progress?.Report((86, string.Empty));
            if (!string.IsNullOrWhiteSpace(info.ChecksumsDownloadUrl) &&
                IsAllowedHttpsGitHubUri(info.ChecksumsDownloadUrl, out Uri? sumsUri))
            {
                string sumsText = await DownloadStringAsync(sumsUri, info.CurrentVersion, ct).ConfigureAwait(false);
                string? expectedHex = FindExpectedSha256(sumsText, info.BundleFileName);
                if (!string.IsNullOrWhiteSpace(expectedHex))
                {
                    await using FileStream fs = File.OpenRead(zipPath);
                    byte[] hashBytes = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
                    string actualHex = Convert.ToHexString(hashBytes).ToLowerInvariant();
                    if (!string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteFile(zipPath);
                        return (false, false, "SHA-256 checksum verification failed; download discarded.");
                    }
                }
            }

            // 3. Extract release bundle safely with Zip-Slip guard (90..98%)
            progress?.Report((92, string.Empty));
            Directory.CreateDirectory(extractDir);
            string extractRootFull = Path.GetFullPath(extractDir);
            if (!extractRootFull.EndsWith(Path.DirectorySeparatorChar))
            {
                extractRootFull += Path.DirectorySeparatorChar;
            }

            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    string targetPath = Path.GetFullPath(Path.Combine(extractRootFull, entry.FullName));
                    if (!targetPath.StartsWith(extractRootFull, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"Blocked unsafe zip entry path: {entry.FullName}");
                    }

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(targetPath);
                    }
                    else
                    {
                        string? parentDir = Path.GetDirectoryName(targetPath);
                        if (!string.IsNullOrWhiteSpace(parentDir))
                        {
                            Directory.CreateDirectory(parentDir);
                        }
                        entry.ExtractToFile(targetPath, overwrite: true);
                    }
                }
            }

            progress?.Report((99, string.Empty));

            string? installPs1 = ResolveInstallerScriptPath(extractDir);
            if (installPs1 is null)
            {
                return (false, false, "Extracted update bundle does not contain a valid Install.ps1 + Service + App payload.");
            }

            // 4. Launch elevated installer outside this MSIX process with UAC prompt.
            // Resolve physical paths so any VFS redirection never leaves elevated PowerShell empty-handed,
            // and wrap execution with Start-Transcript + Pause-on-Error so failures never close silently.
            string physicalInstallPs1 = ResolvePhysicalFilePath(installPs1);
            string logStubPath = Path.Combine(updateDir, "update-install.log");
            File.WriteAllText(logStubPath, string.Empty, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            string physicalLogPath = ResolvePhysicalFilePath(logStubPath);

            string wrapperPath = Path.Combine(updateDir, "Run-Update.ps1");
            string escapedInstall = physicalInstallPs1.Replace("'", "''");
            string escapedLog = physicalLogPath.Replace("'", "''");
            string wrapperContent = $$"""
                $ErrorActionPreference = 'Stop'
                $installScript = '{{escapedInstall}}'
                $logFile = '{{escapedLog}}'
                try { Start-Transcript -Path $logFile -Force | Out-Null } catch {}
                try {
                    if (-not (Test-Path -LiteralPath $installScript)) {
                        throw "Update installer script not found at: $installScript"
                    }
                    & $installScript -RelaunchApp
                    Write-Host ''
                    Write-Host 'Update completed successfully.' -ForegroundColor Green
                    try { Stop-Transcript | Out-Null } catch {}
                    Start-Sleep -Seconds 3
                    exit 0
                }
                catch {
                    Write-Host ''
                    Write-Host "[UPDATE FAILED] $($_.Exception.Message)" -ForegroundColor Red
                    Write-Host "Log file: $logFile" -ForegroundColor Yellow
                    try { Stop-Transcript | Out-Null } catch {}
                    Read-Host 'Press Enter to close this window' | Out-Null
                    exit 1
                }
                """;
            File.WriteAllText(wrapperPath, wrapperContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            string physicalWrapperPs1 = ResolvePhysicalFilePath(wrapperPath);

            string psExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");

            var psi = new ProcessStartInfo
            {
                FileName = psExe,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{physicalWrapperPs1}\"",
                WorkingDirectory = Path.GetDirectoryName(physicalInstallPs1) ?? Path.GetDirectoryName(physicalWrapperPs1) ?? updateDir,
                UseShellExecute = true,
                Verb = "runas"
            };

            Process.Start(psi);
            progress?.Report((100, string.Empty));
            return (true, false, null);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: user declined UAC prompt.
            return (false, true, null);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            return (false, false, "Download cancelled.");
        }
        catch (Exception ex)
        {
            TryDeleteFile(partPath);
            return (false, false, ex.Message);
        }
    }

    private void SetLatestResult(AppUpdateInfo info)
    {
        lock (_stateLock)
        {
            _latestResult = info;
        }
        UpdateStateChanged?.Invoke(info);
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5
        };
        return new HttpClient(handler)
        {
            Timeout = timeout
        };
    }

    private static bool IsAllowedHttpsGitHubUri(string url, [NotNullWhen(true)] out Uri? parsedUri)
    {
        parsedUri = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = uri.Host;
        foreach (string allowed in AllowedDownloadHosts)
        {
            if (string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase))
            {
                parsedUri = uri;
                return true;
            }
        }

        return false;
    }

    private static async Task<string> DownloadStringAsync(Uri uri, Version currentVersion, CancellationToken ct)
    {
        using HttpRequestMessage req = new(HttpMethod.Get, uri);
        req.Headers.UserAgent.Clear();
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("VICTUS-Control-Center", currentVersion.ToString(4)));
        using HttpResponseMessage resp = await ApiHttp.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private static string? FindExpectedSha256(string sumsText, string targetFileName)
    {
        foreach (string rawLine in sumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 &&
                parts[0].Length == 64 &&
                string.Equals(Path.GetFileName(parts[1]), targetFileName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0];
            }
        }
        return null;
    }

    private static string? ResolveInstallerScriptPath(string extractDir)
    {
        string direct = Path.Combine(extractDir, "Install.ps1");
        if (IsValidInstallerRoot(extractDir, direct))
        {
            return direct;
        }

        foreach (string subDir in Directory.EnumerateDirectories(extractDir))
        {
            string candidate = Path.Combine(subDir, "Install.ps1");
            if (IsValidInstallerRoot(subDir, candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool IsValidInstallerRoot(string rootDir, string installPs1Path)
    {
        if (!File.Exists(installPs1Path))
        {
            return false;
        }

        string serviceExe = Path.Combine(rootDir, "Service", "VictusControlCenter.Service.exe");
        string appDir = Path.Combine(rootDir, "App");
        if (!File.Exists(serviceExe) || !Directory.Exists(appDir))
        {
            return false;
        }

        return Directory.EnumerateFiles(appDir, "*.msix").Any();
    }

    private static string SanitizePathSegment(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return string.Concat(value.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c));
    }

    private static string GetStringProp(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;

    private static string GetUpdateStagingRoot()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            return Path.Combine(userProfile, ".victus", "upd");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VictusControlCenter",
            "Updates");
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(
        SafeFileHandle hFile,
        [Out] char[] lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    private static string ResolvePhysicalFilePath(string filePath)
    {
        string fullPath = Path.GetFullPath(filePath);
        try
        {
            using SafeFileHandle handle = File.OpenHandle(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            char[] buffer = new char[512];
            uint len = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
            if (len >= buffer.Length)
            {
                buffer = new char[len + 1];
                len = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
            }

            if (len > 0 && len < buffer.Length)
            {
                string resolved = new(buffer, 0, (int)len);
                if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                {
                    return @"\\" + resolved[8..];
                }
                if (resolved.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                {
                    return resolved[4..];
                }
                return resolved;
            }
        }
        catch
        {
            // Fall back to GetFullPath when handle query is unavailable.
        }

        return fullPath;
    }

    private static async Task<JsonDocument?> TryFetchFirstNonDraftReleaseAsync(Version currentVersion, CancellationToken ct)
    {
        using HttpRequestMessage req = new(HttpMethod.Get, ReleasesListApiUrl);
        req.Headers.UserAgent.Clear();
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("VICTUS-Control-Center", currentVersion.ToString(4)));
        req.Headers.Accept.Clear();
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using HttpResponseMessage resp = await ApiHttp.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        resp.EnsureSuccessStatusCode();
        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (FindFirstNonDraftReleaseElement(doc.RootElement).ValueKind != JsonValueKind.Object)
        {
            doc.Dispose();
            return null;
        }

        return doc;
    }

    private static JsonElement FindFirstNonDraftReleaseElement(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array)
        {
            return default;
        }

        foreach (JsonElement item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            bool isDraft = item.TryGetProperty("draft", out JsonElement draftEl) &&
                           draftEl.ValueKind == JsonValueKind.True;
            if (!isDraft)
            {
                return item;
            }
        }

        return default;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }
}
