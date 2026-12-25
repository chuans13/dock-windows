using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DockWindows.Services;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    NoReleaseYet,
    NetworkError
}

public sealed record ReleaseInfo(
    string TagName,
    Version Version,
    string Title,
    string Body,
    string HtmlUrl,
    string? ZipDownloadUrl,
    string? ZipAssetName,
    long ZipSizeBytes,
    DateTimeOffset? PublishedAt,
    string? ChecksumsUrl = null);

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    Version CurrentVersion,
    ReleaseInfo? LatestRelease,
    string Message);

public sealed class UpdateService
{
    public const string RepoOwner = "chuans13";
    public const string RepoName = "dock-windows";
    public const string RepoUrl = "https://github.com/chuans13/dock-windows";
    public const string ReleasesPageUrl = "https://github.com/chuans13/dock-windows/releases";
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/chuans13/dock-windows/releases/latest";
    internal const long MaxZipBytes = 250L * 1024 * 1024;
    internal const long MaxChecksumsBytes = 64L * 1024;
    internal const int MaxZipEntries = 2000;
    internal const long MaxExtractedBytes = 600L * 1024 * 1024;
    internal const string RollbackBackupFolderName = "_update_rollback_backup";
    internal const string FailureFlagFileName = "update_last_error.txt";

    private static readonly HttpClient SharedClient = CreateHttpClient();
    private readonly object _etagLock = new();
    private string? _lastETag;
    private ReleaseInfo? _lastCachedRelease;

    public static string GetUserPrivateUpdatesRoot()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string dir = Path.Combine(localAppData, "DockWindows", "Updates");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }
        catch
        {
            // Fall through to temp directory.
        }
        return Path.Combine(Path.GetTempPath(), "DockWindows_Updates");
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("DockWindows", FormatNumericVersion(GetCurrentVersion())));
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static Version GetCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        var v = asm.GetName().Version ?? new Version(1, 0, 0);
        return NormalizeVersion(v);
    }

    public static string FormatVersion(Version v)
        => $"v{FormatNumericVersion(v)}";

    private static string FormatNumericVersion(Version v)
        => $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

    private static Version NormalizeVersion(Version v)
        => new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));

    internal static bool TryParseReleaseVersion(string? tagOrVersion, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tagOrVersion))
        {
            return false;
        }

        string s = tagOrVersion.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            s = s[1..].Trim();
        }

        int cut = s.IndexOfAny(['-', '+']);
        if (cut >= 0)
        {
            s = s[..cut].Trim();
        }

        if (!Version.TryParse(s, out var parsed) || parsed is null)
        {
            return false;
        }

        version = NormalizeVersion(parsed);
        return true;
    }

    internal static bool IsNewerVersion(Version current, Version candidate)
        => NormalizeVersion(candidate) > NormalizeVersion(current);

    internal static ReleaseInfo? ParseGitHubReleaseJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
        {
            return null;
        }

        string tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? string.Empty : string.Empty;
        if (!TryParseReleaseVersion(tagName, out var version))
        {
            return null;
        }

        string htmlUrl = root.TryGetProperty("html_url", out var htmlProp) ? htmlProp.GetString() ?? string.Empty : string.Empty;
        if (!IsHttpsUrl(htmlUrl))
        {
            return null;
        }

        string title = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? string.Empty : string.Empty;
        if (string.IsNullOrWhiteSpace(title))
        {
            title = tagName;
        }

        string body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? string.Empty : string.Empty;

        DateTimeOffset? publishedAt = null;
        if (root.TryGetProperty("published_at", out var pubProp) && pubProp.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(pubProp.GetString(), out var parsedDate))
        {
            publishedAt = parsedDate;
        }

        string? bestZipUrl = null;
        string? bestZipName = null;
        long bestZipSize = 0;
        int bestScore = -1;
        string? checksumsUrl = null;

        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string assetName = asset.TryGetProperty("name", out var aNameProp) ? aNameProp.GetString() ?? string.Empty : string.Empty;
                string downloadUrl = asset.TryGetProperty("browser_download_url", out var aUrlProp) ? aUrlProp.GetString() ?? string.Empty : string.Empty;
                long size = asset.TryGetProperty("size", out var aSizeProp) && aSizeProp.TryGetInt64(out long s) ? s : 0;

                if (!IsHttpsUrl(downloadUrl))
                {
                    continue;
                }

                if (string.Equals(assetName, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(assetName, "SHA256SUMS", StringComparison.OrdinalIgnoreCase)
                    || assetName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    checksumsUrl ??= downloadUrl;
                    continue;
                }

                if (!assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int score = 1;
                if (assetName.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
                {
                    score += 4;
                }
                if (assetName.Contains("DockWindows", StringComparison.OrdinalIgnoreCase))
                {
                    score += 2;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestZipUrl = downloadUrl;
                    bestZipName = assetName;
                    bestZipSize = size;
                }
            }
        }

        return new ReleaseInfo(tagName, version, title, body, htmlUrl, bestZipUrl, bestZipName, bestZipSize, publishedAt, checksumsUrl);
    }

    internal static bool TryParseExpectedSha256(string checksumText, string assetFileName, out string expectedHex)
    {
        expectedHex = string.Empty;
        if (string.IsNullOrWhiteSpace(checksumText) || string.IsNullOrWhiteSpace(assetFileName))
        {
            return false;
        }

        foreach (string rawLine in checksumText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length < 64 || line.StartsWith('#'))
            {
                continue;
            }

            // Format: "<64-hex>  <filename>" or "<64-hex> *<filename>"
            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            string candidateHash = parts[0].Trim();
            if (candidateHash.Length != 64 || !candidateHash.All(Uri.IsHexDigit))
            {
                continue;
            }

            string fileToken = parts[^1].Trim().TrimStart('*');
            string fileOnly = Path.GetFileName(fileToken.Replace('/', '\\'));
            if (string.Equals(fileOnly, assetFileName, StringComparison.OrdinalIgnoreCase))
            {
                expectedHex = candidateHash.ToLowerInvariant();
                return true;
            }
        }

        return false;
    }

    internal static string ComputeFileSha256Hex(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        var current = GetCurrentVersion();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            string? cachedETag;
            ReleaseInfo? cachedRelease;
            lock (_etagLock)
            {
                cachedETag = _lastETag;
                cachedRelease = _lastCachedRelease;
            }
            if (!string.IsNullOrWhiteSpace(cachedETag) && EntityTagHeaderValue.TryParse(cachedETag, out var etagVal))
            {
                request.Headers.IfNoneMatch.Add(etagVal);
            }

            using var response = await SharedClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

            if (response.StatusCode == HttpStatusCode.NotModified && cachedRelease is not null)
            {
                return BuildCheckResult(current, cachedRelease);
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.NoReleaseYet,
                    current,
                    null,
                    "GitHub 仓库暂未发布 Release 版本");
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.NetworkError,
                    current,
                    null,
                    "GitHub 接口请求受限（频率限制），请稍后再试");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.NetworkError,
                    current,
                    null,
                    $"检查更新失败（HTTP {(int)response.StatusCode}）");
            }

            string json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            var release = ParseGitHubReleaseJson(json);
            if (release is null)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.NoReleaseYet,
                    current,
                    null,
                    "未检测到可用的正式 Release 版本");
            }

            if (response.Headers.ETag is not null)
            {
                lock (_etagLock)
                {
                    _lastETag = response.Headers.ETag.ToString();
                    _lastCachedRelease = release;
                }
            }

            return BuildCheckResult(current, release);
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.NetworkError,
                current,
                null,
                ct.IsCancellationRequested ? "已取消检查更新" : "连接 GitHub 超时，请检查网络或代理");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.NetworkError,
                current,
                null,
                $"检查更新失败：{ex.Message}");
        }
    }

    private static UpdateCheckResult BuildCheckResult(Version current, ReleaseInfo release)
    {
        if (IsNewerVersion(current, release.Version))
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.UpdateAvailable,
                current,
                release,
                $"发现新版本 {FormatVersion(release.Version)}（当前 {FormatVersion(current)}）");
        }

        return new UpdateCheckResult(
            UpdateCheckStatus.UpToDate,
            current,
            release,
            $"当前已是最新版本（{FormatVersion(current)}）");
    }

    internal static string ResolveStagingPayloadRoot(string stagingDir)
    {
        if (File.Exists(Path.Combine(stagingDir, "DockWindows.exe")))
        {
            return stagingDir;
        }

        var subDirs = Directory.GetDirectories(stagingDir)
            .Where(d => File.Exists(Path.Combine(d, "DockWindows.exe")))
            .ToList();

        if (subDirs.Count == 1)
        {
            return subDirs[0];
        }

        throw new InvalidOperationException("更新包结构无效：未找到唯一的 DockWindows.exe。");
    }

    public async Task<string> DownloadAndStageZipAsync(
        ReleaseInfo release,
        string updatesRootDir,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(release.ZipDownloadUrl)
            || !IsHttpsUrl(release.ZipDownloadUrl)
            || string.IsNullOrWhiteSpace(release.ZipAssetName))
        {
            throw new InvalidOperationException("当前 Release 未附带可下载的 ZIP 更新包。");
        }

        if (string.IsNullOrWhiteSpace(release.ChecksumsUrl) || !IsHttpsUrl(release.ChecksumsUrl))
        {
            throw new InvalidOperationException("当前 Release 缺少 SHA256SUMS 校验文件，已阻止自动安装；请点击「打开 GitHub 发布页」手动核验后下载。");
        }

        if (Directory.Exists(updatesRootDir))
        {
            Directory.Delete(updatesRootDir, recursive: true);
        }
        Directory.CreateDirectory(updatesRootDir);

        string zipPath = Path.Combine(updatesRootDir, "release.zip");
        string stagingDir = Path.Combine(updatesRootDir, "staging");
        Directory.CreateDirectory(stagingDir);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(5));

        // 1. Download checksums manifest first (strict size cap)
        string checksumsText;
        using (var sumReq = new HttpRequestMessage(HttpMethod.Get, release.ChecksumsUrl))
        using (var sumResp = await SharedClient.SendAsync(sumReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token))
        {
            sumResp.EnsureSuccessStatusCode();
            if (sumResp.Content.Headers.ContentLength is > MaxChecksumsBytes)
            {
                throw new InvalidOperationException("校验文件大小超出安全上限。");
            }
            await using var sumStream = await sumResp.Content.ReadAsStreamAsync(timeoutCts.Token);
            using var ms = new MemoryStream();
            byte[] buf = new byte[4096];
            int n;
            while ((n = await sumStream.ReadAsync(buf, timeoutCts.Token)) > 0)
            {
                if (ms.Length + n > MaxChecksumsBytes)
                {
                    throw new InvalidOperationException("校验文件大小超出安全上限。");
                }
                ms.Write(buf, 0, n);
            }
            checksumsText = Encoding.UTF8.GetString(ms.ToArray());
        }

        if (!TryParseExpectedSha256(checksumsText, release.ZipAssetName, out string expectedSha256))
        {
            throw new InvalidOperationException($"校验文件中未找到 {release.ZipAssetName} 的 SHA-256 记录，已中止更新。");
        }

        // 2. Download ZIP package (enforcing maximum byte cap)
        using (var request = new HttpRequestMessage(HttpMethod.Get, release.ZipDownloadUrl))
        using (var response = await SharedClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token))
        {
            response.EnsureSuccessStatusCode();
            long totalBytes = response.Content.Headers.ContentLength ?? release.ZipSizeBytes;
            if (totalBytes > MaxZipBytes)
            {
                throw new InvalidOperationException("更新包体积超出安全上限（250 MB），已中止下载。");
            }

            await using var src = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            await using var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            byte[] buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, timeoutCts.Token)) > 0)
            {
                received += read;
                if (received > MaxZipBytes)
                {
                    throw new InvalidOperationException("更新包体积超出安全上限（250 MB），已中止下载。");
                }
                await dst.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token);
                if (totalBytes > 0)
                {
                    progress?.Report(Math.Clamp(received * 100.0 / totalBytes, 0, 100));
                }
            }
        }

        progress?.Report(100);

        // 3. Verify SHA-256 integrity BEFORE extracting anything
        string actualSha256 = ComputeFileSha256Hex(zipPath);
        if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("更新包 SHA-256 校验失败，文件可能已损坏或被篡改，已阻止安装。");
        }

        // 4. Safe extraction with Zip-Slip & zip-bomb limits
        string stagingFull = Path.GetFullPath(stagingDir);
        if (!stagingFull.EndsWith(Path.DirectorySeparatorChar))
        {
            stagingFull += Path.DirectorySeparatorChar;
        }

        int entryCount = 0;
        long totalExtractedBytes = 0;
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            if (archive.Entries.Count > MaxZipEntries)
            {
                throw new InvalidOperationException("更新包文件数量超出安全上限，已中止解压。");
            }

            byte[] copyBuf = new byte[81920];
            foreach (var entry in archive.Entries)
            {
                entryCount++;
                if (entryCount > MaxZipEntries)
                {
                    throw new InvalidOperationException("更新包文件数量超出安全上限，已中止解压。");
                }

                string destinationPath = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName));
                if (!destinationPath.StartsWith(stagingFull, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"更新包包含不安全路径：{entry.FullName}");
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                string? parent = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                await using var entryStream = entry.Open();
                await using var outFile = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                int read;
                while ((read = await entryStream.ReadAsync(copyBuf, timeoutCts.Token)) > 0)
                {
                    totalExtractedBytes += read;
                    if (totalExtractedBytes > MaxExtractedBytes)
                    {
                        throw new InvalidOperationException("更新包解压后体积超出安全上限，已中止解压。");
                    }
                    await outFile.WriteAsync(copyBuf.AsMemory(0, read), timeoutCts.Token);
                }
            }
        }

        string payloadRoot = ResolveStagingPayloadRoot(stagingDir);

        // Never overwrite portable user data directory
        string accidentalDataDir = Path.Combine(payloadRoot, "data");
        if (Directory.Exists(accidentalDataDir))
        {
            Directory.Delete(accidentalDataDir, recursive: true);
        }

        return payloadRoot;
    }

    internal static string BuildUpdaterScript(
        int targetPid,
        string payloadDir,
        string installDir,
        string exePath,
        string cleanupDir,
        string? failureFlagPath = null)
    {
        static string Esc(string value) => value.Replace("'", "''");
        string flagPath = failureFlagPath ?? string.Empty;

        return $$"""
            $ErrorActionPreference = 'Stop'
            $targetPid = {{targetPid}}
            $payloadDir = '{{Esc(payloadDir)}}'
            $installDir = '{{Esc(installDir)}}'
            $exePath = '{{Esc(exePath)}}'
            $cleanupDir = '{{Esc(cleanupDir)}}'
            $failureFlagPath = '{{Esc(flagPath)}}'
            $backupName = '{{RollbackBackupFolderName}}'
            $flagName = '{{FailureFlagFileName}}'

            function Write-FailureFlag([string]$msg) {
                if ([string]::IsNullOrWhiteSpace($failureFlagPath)) { return }
                try {
                    $dir = Split-Path -Parent $failureFlagPath
                    if ($dir -and -not (Test-Path -LiteralPath $dir)) {
                        New-Item -ItemType Directory -Path $dir -Force | Out-Null
                    }
                    [System.IO.File]::WriteAllText($failureFlagPath, $msg, [System.Text.Encoding]::UTF8)
                } catch { }
            }

            $exited = $false
            for ($i = 0; $i -lt 60; $i++) {
                if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) {
                    $exited = $true
                    break
                }
                Start-Sleep -Milliseconds 500
            }

            if (-not $exited) {
                Write-FailureFlag "更新未执行：旧版本进程（PID $targetPid）未能在 30 秒内退出。"
                exit 1
            }

            $srcFull = [System.IO.Path]::GetFullPath($payloadDir).TrimEnd('\')
            $dstFull = [System.IO.Path]::GetFullPath($installDir).TrimEnd('\')
            $backupDir = Join-Path $dstFull $backupName

            $movedToBackup = $false
            $updated = $false
            $lastErr = ''

            for ($attempt = 1; $attempt -le 6; $attempt++) {
                try {
                    if (Test-Path -LiteralPath $backupDir) {
                        Remove-Item -LiteralPath $backupDir -Recurse -Force
                    }
                    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null

                    # 1. Move current installation files into rollback backup (excluding data/ & backup)
                    Get-ChildItem -LiteralPath $dstFull -Force | ForEach-Object {
                        if ($_.Name -ieq 'data' -or $_.Name -ieq $backupName -or $_.Name -ieq $flagName) {
                            return
                        }
                        Move-Item -LiteralPath $_.FullName -Destination (Join-Path $backupDir $_.Name) -Force
                    }
                    $movedToBackup = $true

                    # 2. Copy new payload files into install dir (excluding data/)
                    Get-ChildItem -LiteralPath $srcFull -Force | ForEach-Object {
                        if ($_.Name -ieq 'data' -or $_.Name -ieq $backupName) {
                            return
                        }
                        $targetPath = Join-Path $dstFull $_.Name
                        if ($_.PSIsContainer) {
                            Copy-Item -LiteralPath $_.FullName -Destination $dstFull -Recurse -Force
                        } else {
                            Copy-Item -LiteralPath $_.FullName -Destination $targetPath -Force
                        }
                    }
                    $updated = $true
                    break
                } catch {
                    $lastErr = $_.Exception.Message
                    if ($movedToBackup) {
                        # Rollback partial new files and restore previous version
                        try {
                            Get-ChildItem -LiteralPath $dstFull -Force | ForEach-Object {
                                if ($_.Name -ieq 'data' -or $_.Name -ieq $backupName -or $_.Name -ieq $flagName) {
                                    return
                                }
                                Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
                            }
                            Get-ChildItem -LiteralPath $backupDir -Force | ForEach-Object {
                                Move-Item -LiteralPath $_.FullName -Destination (Join-Path $dstFull $_.Name) -Force -ErrorAction SilentlyContinue
                            }
                        } catch { }
                        $movedToBackup = $false
                    }
                    Start-Sleep -Milliseconds 400
                }
            }

            if ($updated) {
                try {
                    if (Test-Path -LiteralPath $backupDir) {
                        Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
                    }
                    if ($failureFlagPath -and (Test-Path -LiteralPath $failureFlagPath)) {
                        Remove-Item -LiteralPath $failureFlagPath -Force -ErrorAction SilentlyContinue
                    }
                } catch { }
            } else {
                Write-FailureFlag "更新失败并已尝试回滚至旧版本：$lastErr"
            }

            if (Test-Path -LiteralPath $exePath) {
                Start-Process -FilePath $exePath -WorkingDirectory $dstFull
            }

            try {
                if (Test-Path -LiteralPath $cleanupDir) {
                    Remove-Item -LiteralPath $cleanupDir -Recurse -Force -ErrorAction SilentlyContinue
                }
            } catch {
            }

            try {
                if ($PSCommandPath -and (Test-Path -LiteralPath $PSCommandPath)) {
                    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
                }
            } catch {
            }
            """;
    }

    public bool LaunchUpdaterAndPrepareExit(
        string payloadDir,
        string updatesRootDir,
        out string? errorMessage,
        string? failureFlagPath = null)
    {
        errorMessage = null;
        try
        {
            string installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string exePath = Environment.ProcessPath ?? Path.Combine(installDir, "DockWindows.exe");
            int pid = Environment.ProcessId;

            string script = BuildUpdaterScript(pid, payloadDir, installDir, exePath, updatesRootDir, failureFlagPath);
            string scriptDir = GetUserPrivateUpdatesRoot();
            Directory.CreateDirectory(scriptDir);
            string scriptPath = Path.Combine(scriptDir, $"DockWindows_Updater_{Guid.NewGuid():N}.ps1");

            // UTF-8 with BOM ensures Windows PowerShell 5.1 parses non-ASCII/Chinese paths accurately.
            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            bool needsElevation = !CanWriteToDirectory(installDir);
            var psi = new ProcessStartInfo("powershell.exe")
            {
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            if (needsElevation)
            {
                psi.Verb = "runas";
            }

            Process.Start(psi);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            errorMessage = "已取消管理员授权，未执行更新安装。";
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = $"启动更新安装程序失败：{ex.Message}";
            return false;
        }
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".write_probe_{Guid.NewGuid():N}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsHttpsUrl(string? url)
        => !string.IsNullOrWhiteSpace(url) && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch errors.
        }
    }
}
