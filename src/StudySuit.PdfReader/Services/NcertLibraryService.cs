using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using StudySuit.PdfReader.Models;

namespace StudySuit.PdfReader.Services;

public interface INcertLibraryService
{
    IReadOnlyList<NcertBookItem> GetAllBooks();
    string GetLibraryRootDirectory();
    Task RefreshDownloadStatesAsync(IEnumerable<NcertBookItem> books);
    Task<string> DownloadBookAsync(
        NcertBookItem book,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken ct = default);
    Task DeleteBookAsync(NcertBookItem book);
}

public sealed class NcertLibraryService : INcertLibraryService
{
    private readonly HttpClient _http;
    private readonly string _libraryRoot;
    private readonly SemaphoreSlim _catalogSyncLock = new(1, 1);
    private ConcurrentDictionary<string, int>? _officialChapterCounts;

    private const int ZipChunkSizeBytes = 4 * 1024 * 1024; // 4 MB chunks bypass NCERT's non-Range ZIP block
    private const int PdfChunkSizeBytes = 2 * 1024 * 1024; // 2 MB chunks for resilient PDF resume
    private const int MaxRetriesPerRequest = 4;

    public NcertLibraryService(HttpClient? httpClient = null, string? customLibraryRoot = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        if (!_http.DefaultRequestHeaders.Contains("User-Agent"))
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");
        }
        if (!_http.DefaultRequestHeaders.Contains("Referer"))
        {
            _http.DefaultRequestHeaders.Add("Referer", "https://ncert.nic.in/textbook.php");
        }

        _libraryRoot = customLibraryRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StudySuit.PdfReader",
            "library",
            "ncert");

        try
        {
            Directory.CreateDirectory(_libraryRoot);
        }
        catch
        {
        }
    }

    public string GetLibraryRootDirectory() => _libraryRoot;

    public IReadOnlyList<NcertBookItem> GetAllBooks()
    {
        var list = new List<NcertBookItem>();
        foreach (var b in NcertLibraryCatalog.AllBooks)
        {
            var item = new NcertBookItem
            {
                Code = b.Code,
                Title = b.Title,
                ShortTitle = b.ShortTitle,
                ClassNumber = b.ClassNumber,
                Subject = b.Subject,
                SubjectCategory = b.SubjectCategory,
                Description = b.Description,
                BadgeColorHex = b.BadgeColorHex,
                EstimatedSizeDisplay = b.EstimatedSizeDisplay,
                TotalChapters = b.TotalChapters
            };
            PopulateBookFromDisk(item);
            list.Add(item);
        }

        return list;
    }

    public Task RefreshDownloadStatesAsync(IEnumerable<NcertBookItem> books)
    {
        foreach (var b in books)
        {
            PopulateBookFromDisk(b);
        }

        return Task.CompletedTask;
    }

    private static void RunOnUIThread(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(action);
        }
        else
        {
            action();
        }
    }

    private static bool IsValidPdfFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var fi = new FileInfo(path);
            if (fi.Length < 1024) return false;

            Span<byte> header = stackalloc byte[5];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.Read(header);
            return read == 5 &&
                   header[0] == (byte)'%' &&
                   header[1] == (byte)'P' &&
                   header[2] == (byte)'D' &&
                   header[3] == (byte)'F' &&
                   header[4] == (byte)'-';
        }
        catch
        {
            return false;
        }
    }

    private void PopulateBookFromDisk(NcertBookItem book)
    {
        string bookDir = Path.Combine(_libraryRoot, book.Code);
        if (!Directory.Exists(bookDir))
        {
            RunOnUIThread(() =>
            {
                book.IsDownloaded = false;
                book.PrimaryPdfPath = null;
                book.ClearChapters();
                book.DownloadStatusText = "Available to Download";
            });
            return;
        }

        // Remove any corrupt non-PDF files (e.g. HTML soft-404 pages saved during failed requests)
        foreach (var candidate in Directory.GetFiles(bookDir, "*.pdf"))
        {
            if (!IsValidPdfFile(candidate))
            {
                try { File.Delete(candidate); } catch { }
            }
        }

        var pdfFiles = Directory.GetFiles(bookDir, "*.pdf")
            .OrderBy(f =>
            {
                string name = Path.GetFileName(f).ToLowerInvariant();
                if (name.Contains("ps")) return -1;
                if (name.Contains("an") || name.Contains("a1") || name.Contains("a2")) return 9999;
                var m = Regex.Match(name, @"(\d+)\.pdf");
                return m.Success && int.TryParse(m.Groups[1].Value, out int n) ? n : 500;
            })
            .ToList();

        if (pdfFiles.Count == 0)
        {
            RunOnUIThread(() =>
            {
                book.IsDownloaded = false;
                book.PrimaryPdfPath = null;
                book.ClearChapters();
                book.DownloadStatusText = "Available to Download";
            });
            return;
        }

        string? preferredPrimary = null;
        int chapterIdx = 1;
        int numberedChapterCount = 0;
        var chapterList = new List<NcertChapterItem>();

        foreach (var path in pdfFiles)
        {
            string fname = Path.GetFileName(path);
            int chNum = ExtractChapterNumber(fname, chapterIdx);

            bool isSpecial = fname.Contains("ps", StringComparison.OrdinalIgnoreCase) ||
                             fname.Contains("an", StringComparison.OrdinalIgnoreCase);

            if (!isSpecial && Regex.IsMatch(fname, $@"^{Regex.Escape(book.Code)}\d+\.pdf$", RegexOptions.IgnoreCase))
            {
                numberedChapterCount++;
            }

            string title = FormatChapterTitle(book, fname, chNum);
            chapterList.Add(new NcertChapterItem
            {
                ChapterNumber = chNum,
                Title = title,
                FileName = fname,
                FilePath = path,
                IsAvailable = true
            });

            if (preferredPrimary is null && (fname.Contains("01", StringComparison.OrdinalIgnoreCase) || !fname.Contains("ps", StringComparison.OrdinalIgnoreCase)))
            {
                preferredPrimary = path;
            }

            chapterIdx++;
        }

        string primary = preferredPrimary ?? pdfFiles[0];
        int expected = Math.Max(1, book.TotalChapters);
        bool isComplete = numberedChapterCount >= expected;

        string statusText = isComplete
            ? $"{numberedChapterCount} Chapters Downloaded • Complete"
            : $"{numberedChapterCount} of {expected} Chapters (Incomplete) • Click to complete";

        RunOnUIThread(() =>
        {
            book.IsDownloaded = isComplete;
            book.PrimaryPdfPath = primary;
            book.DownloadStatusText = statusText;
            book.UpdateChapters(chapterList);
        });
    }

    private async Task<int> ResolveExpectedChaptersAsync(NcertBookItem book, CancellationToken ct)
    {
        if (_officialChapterCounts is null)
        {
            await _catalogSyncLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_officialChapterCounts is null)
                {
                    var map = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        cts.CancelAfter(TimeSpan.FromSeconds(12));
                        using var req = new HttpRequestMessage(HttpMethod.Get, "https://ncert.nic.in/textbook.php");
                        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                        if (resp.IsSuccessStatusCode)
                        {
                            string html = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                            foreach (Match m in Regex.Matches(html, @"textbook\.php\?([a-z0-9]+)=0-(\d+)", RegexOptions.IgnoreCase))
                            {
                                if (int.TryParse(m.Groups[2].Value, out int count) && count > 0)
                                {
                                    map[m.Groups[1].Value] = count;
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                    _officialChapterCounts = map;
                }
            }
            finally
            {
                _catalogSyncLock.Release();
            }
        }

        if (_officialChapterCounts.TryGetValue(book.Code, out int officialCount) && officialCount > 0)
        {
            if (book.TotalChapters != officialCount)
            {
                RunOnUIThread(() => book.TotalChapters = officialCount);
            }
            return officialCount;
        }

        return Math.Max(1, book.TotalChapters);
    }

    public async Task<string> DownloadBookAsync(
        NcertBookItem book,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        RunOnUIThread(() =>
        {
            book.IsDownloading = true;
            book.DownloadProgressPercent = 0;
            book.DownloadStatusText = "Syncing NCERT textbook index...";
        });
        progress?.Report((2, "Syncing NCERT textbook index..."));

        string bookDir = Path.Combine(_libraryRoot, book.Code);
        Directory.CreateDirectory(bookDir);

        int expectedChapters = await ResolveExpectedChaptersAsync(book, ct).ConfigureAwait(false);

        // Clean any corrupt partial files before starting
        PopulateBookFromDisk(book);

        // If we don't yet have any chapters (or most are missing), try official complete ZIP via chunked HTTP Range requests!
        int existingValidCount = CountValidNumberedChapters(book, bookDir);
        if (existingValidCount < expectedChapters)
        {
            // Only fetch full ZIP if less than half of chapters are already present on disk
            if (existingValidCount <= expectedChapters / 2)
            {
                await TryDownloadAndExtractZipViaRangeAsync(book, bookDir, progress, ct).ConfigureAwait(false);
            }

            // Always verify and download EVERY missing chapter individually so 100% of chapters are guaranteed!
            await DownloadMissingChaptersAsync(book, bookDir, expectedChapters, progress, ct).ConfigureAwait(false);
        }

        PopulateBookFromDisk(book);

        int finalChapterCount = CountValidNumberedChapters(book, bookDir);
        bool allDone = finalChapterCount >= expectedChapters;

        RunOnUIThread(() =>
        {
            book.IsDownloading = false;
            book.DownloadProgressPercent = allDone ? 100 : Math.Round((double)finalChapterCount / expectedChapters * 100.0);
            book.IsDownloaded = allDone;
            book.DownloadStatusText = allDone
                ? $"{finalChapterCount} Chapters Downloaded • Ready"
                : $"Downloaded {finalChapterCount} of {expectedChapters} chapters (retry to finish missing)";
        });
        progress?.Report((100, book.DownloadStatusText));

        return book.PrimaryPdfPath ?? string.Empty;
    }

    private int CountValidNumberedChapters(NcertBookItem book, string bookDir)
    {
        if (!Directory.Exists(bookDir)) return 0;
        int count = 0;
        foreach (var path in Directory.GetFiles(bookDir, "*.pdf"))
        {
            string fname = Path.GetFileName(path);
            if (Regex.IsMatch(fname, $@"^{Regex.Escape(book.Code)}\d+\.pdf$", RegexOptions.IgnoreCase) &&
                IsValidPdfFile(path))
            {
                count++;
            }
        }
        return count;
    }

    private async Task<bool> TryDownloadAndExtractZipViaRangeAsync(
        NcertBookItem book,
        string bookDir,
        IProgress<(double Percent, string Status)>? progress,
        CancellationToken ct)
    {
        string zipUrl = $"https://ncert.nic.in/textbook/pdf/{book.Code}dd.zip";
        string tempZip = Path.Combine(bookDir, $"temp_{book.Code}.zip");

        try
        {
            // Probe first 64 KB with Range header (ncert.nic.in serves HTML on plain GET for large ZIPs,
            // but serves real 206 Partial Content application/zip with Range headers!)
            byte[]? firstChunk = null;
            long totalBytes = -1;
            bool supportsRange = false;

            using (var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                probeCts.CancelAfter(TimeSpan.FromSeconds(25));
                using var req = CreateNcertRequest(zipUrl, rangeStart: 0, rangeEnd: 65535);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, probeCts.Token).ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode || IsHtmlContentType(resp.Content.Headers.ContentType))
                {
                    return false;
                }

                firstChunk = await resp.Content.ReadAsByteArrayAsync(probeCts.Token).ConfigureAwait(false);
                if (firstChunk.Length < 4 || firstChunk[0] != (byte)'P' || firstChunk[1] != (byte)'K')
                {
                    return false;
                }

                if (resp.StatusCode == System.Net.HttpStatusCode.PartialContent &&
                    resp.Content.Headers.ContentRange?.Length is long crLen && crLen > 0)
                {
                    supportsRange = true;
                    totalBytes = crLen;
                }
                else
                {
                    totalBytes = firstChunk.Length;
                }
            }

            if (firstChunk is null || totalBytes <= 0)
            {
                return false;
            }

            await using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                await fs.WriteAsync(firstChunk, ct).ConfigureAwait(false);
                long downloaded = firstChunk.Length;

                if (supportsRange)
                {
                    while (downloaded < totalBytes)
                    {
                        ct.ThrowIfCancellationRequested();
                        long end = Math.Min(totalBytes - 1, downloaded + ZipChunkSizeBytes - 1);
                        byte[]? chunk = await FetchRangeChunkWithRetryAsync(zipUrl, downloaded, end, ct).ConfigureAwait(false);
                        if (chunk is null || chunk.Length == 0)
                        {
                            return false;
                        }

                        await fs.WriteAsync(chunk, ct).ConfigureAwait(false);
                        downloaded += chunk.Length;

                        double pct = Math.Min(75.0, (double)downloaded / totalBytes * 75.0);
                        string mbStr = $"{downloaded / (1024.0 * 1024.0):F1} MB / {totalBytes / (1024.0 * 1024.0):F1} MB";
                        string status = $"Downloading {book.ShortTitle} ({pct:F0}%) • {mbStr}";
                        RunOnUIThread(() =>
                        {
                            book.DownloadProgressPercent = pct;
                            book.DownloadStatusText = status;
                        });
                        progress?.Report((pct, status));
                    }
                }
            }

            if (File.Exists(tempZip) && new FileInfo(tempZip).Length > 10000)
            {
                RunOnUIThread(() =>
                {
                    book.DownloadProgressPercent = 78;
                    book.DownloadStatusText = "Extracting all chapters...";
                });
                progress?.Report((78, "Extracting all chapters..."));

                await Task.Run(() =>
                {
                    using var archive = ZipFile.OpenRead(tempZip);
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.FullName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        {
                            string destPath = Path.Combine(bookDir, Path.GetFileName(entry.FullName));
                            entry.ExtractToFile(destPath, overwrite: true);
                            if (!IsValidPdfFile(destPath))
                            {
                                try { File.Delete(destPath); } catch { }
                            }
                        }
                    }
                }, ct).ConfigureAwait(false);

                return CountValidNumberedChapters(book, bookDir) > 0;
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempZip)) File.Delete(tempZip);
            }
            catch
            {
            }
        }

        return false;
    }

    private async Task DownloadMissingChaptersAsync(
        NcertBookItem book,
        string bookDir,
        int expectedChapters,
        IProgress<(double Percent, string Status)>? progress,
        CancellationToken ct)
    {
        // Build complete list of suffixes: Prelims, ALL chapters 1..expectedChapters, and Answers
        var requiredSuffixes = new List<string> { "ps" };
        for (int ch = 1; ch <= expectedChapters; ch++)
        {
            requiredSuffixes.Add($"{ch:D2}");
        }
        requiredSuffixes.Add("an");

        var missing = requiredSuffixes
            .Where(suf => !IsValidPdfFile(Path.Combine(bookDir, $"{book.Code}{suf}.pdf")))
            .ToList();

        if (missing.Count == 0)
        {
            return;
        }

        int totalToFetch = missing.Count;
        int completedCount = 0;
        using var concurrency = new SemaphoreSlim(2); // 2 parallel chapter downloads balance speed & NCERT stability

        var tasks = missing.Select(async suf =>
        {
            await concurrency.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                await DownloadSinglePdfWithRetryAsync(book, suf, bookDir, ct).ConfigureAwait(false);
                int done = Interlocked.Increment(ref completedCount);

                double basePct = book.DownloadProgressPercent > 75 ? 78 : 5;
                double pct = Math.Min(98.0, basePct + ((double)done / totalToFetch) * (98.0 - basePct));
                int validSoFar = CountValidNumberedChapters(book, bookDir);
                string statusMsg = $"Downloading chapters ({validSoFar}/{expectedChapters} complete)...";

                RunOnUIThread(() =>
                {
                    book.DownloadProgressPercent = pct;
                    book.DownloadStatusText = statusMsg;
                });
                progress?.Report((pct, statusMsg));
            }
            finally
            {
                concurrency.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<bool> DownloadSinglePdfWithRetryAsync(
        NcertBookItem book,
        string suffix,
        string bookDir,
        CancellationToken ct)
    {
        string fileName = $"{book.Code}{suffix}.pdf";
        string destPath = Path.Combine(bookDir, fileName);
        if (IsValidPdfFile(destPath))
        {
            return true;
        }

        string url = $"https://ncert.nic.in/textbook/pdf/{fileName}";
        string tmpPath = destPath + ".part";

        for (int attempt = 1; attempt <= MaxRetriesPerRequest; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Alternate between direct GET (attempt 1,3) and chunked Range download (attempt 2,4)
                bool useRangeChunks = attempt % 2 == 0;
                bool ok = useRangeChunks
                    ? await TryDownloadPdfViaRangeChunksAsync(url, tmpPath, ct).ConfigureAwait(false)
                    : await TryDownloadPdfDirectAsync(url, tmpPath, ct).ConfigureAwait(false);

                if (ok && IsValidPdfFile(tmpPath))
                {
                    File.Move(tmpPath, destPath, overwrite: true);
                    return true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }

            if (attempt < MaxRetriesPerRequest)
            {
                await Task.Delay(500 * attempt, ct).ConfigureAwait(false);
            }
        }

        return false;
    }

    private async Task<bool> TryDownloadPdfDirectAsync(string url, string tmpPath, CancellationToken ct)
    {
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(55));

        using var req = CreateNcertRequest(url);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode || IsHtmlContentType(resp.Content.Headers.ContentType))
        {
            return false;
        }

        await using var contentStream = await resp.Content.ReadAsStreamAsync(reqCts.Token).ConfigureAwait(false);
        byte[] header = new byte[5];
        int headerRead = await ReadExactAsync(contentStream, header, reqCts.Token).ConfigureAwait(false);
        if (headerRead < 5 ||
            header[0] != (byte)'%' || header[1] != (byte)'P' || header[2] != (byte)'D' || header[3] != (byte)'F' || header[4] != (byte)'-')
        {
            return false;
        }

        await using var fileStream = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        await fileStream.WriteAsync(header.AsMemory(0, headerRead), reqCts.Token).ConfigureAwait(false);
        await contentStream.CopyToAsync(fileStream, 81920, reqCts.Token).ConfigureAwait(false);
        await fileStream.FlushAsync(reqCts.Token).ConfigureAwait(false);

        if (resp.Content.Headers.ContentLength is long expectedLen &&
            fileStream.Length < expectedLen)
        {
            return false;
        }

        return true;
    }

    private async Task<bool> TryDownloadPdfViaRangeChunksAsync(string url, string tmpPath, CancellationToken ct)
    {
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(TimeSpan.FromSeconds(25));

        using var probeReq = CreateNcertRequest(url, rangeStart: 0, rangeEnd: 65535);
        using var probeResp = await _http.SendAsync(probeReq, HttpCompletionOption.ResponseContentRead, probeCts.Token).ConfigureAwait(false);

        if (!probeResp.IsSuccessStatusCode || IsHtmlContentType(probeResp.Content.Headers.ContentType))
        {
            return false;
        }

        byte[] first = await probeResp.Content.ReadAsByteArrayAsync(probeCts.Token).ConfigureAwait(false);
        if (first.Length < 5 ||
            first[0] != (byte)'%' || first[1] != (byte)'P' || first[2] != (byte)'D' || first[3] != (byte)'F' || first[4] != (byte)'-')
        {
            return false;
        }

        await using var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        await fs.WriteAsync(first, ct).ConfigureAwait(false);

        if (probeResp.StatusCode == System.Net.HttpStatusCode.PartialContent &&
            probeResp.Content.Headers.ContentRange?.Length is long totalBytes &&
            totalBytes > first.Length)
        {
            long downloaded = first.Length;
            while (downloaded < totalBytes)
            {
                ct.ThrowIfCancellationRequested();
                long end = Math.Min(totalBytes - 1, downloaded + PdfChunkSizeBytes - 1);
                byte[]? chunk = await FetchRangeChunkWithRetryAsync(url, downloaded, end, ct).ConfigureAwait(false);
                if (chunk is null || chunk.Length == 0)
                {
                    return false;
                }
                await fs.WriteAsync(chunk, ct).ConfigureAwait(false);
                downloaded += chunk.Length;
            }
        }

        await fs.FlushAsync(ct).ConfigureAwait(false);
        return true;
    }

    private async Task<byte[]?> FetchRangeChunkWithRetryAsync(string url, long start, long end, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= MaxRetriesPerRequest; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                chunkCts.CancelAfter(TimeSpan.FromSeconds(35));

                using var req = CreateNcertRequest(url, start, end);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, chunkCts.Token).ConfigureAwait(false);

                if (resp.StatusCode == System.Net.HttpStatusCode.PartialContent &&
                    !IsHtmlContentType(resp.Content.Headers.ContentType))
                {
                    byte[] bytes = await resp.Content.ReadAsByteArrayAsync(chunkCts.Token).ConfigureAwait(false);
                    if (bytes.Length > 0)
                    {
                        return bytes;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }

            if (attempt < MaxRetriesPerRequest)
            {
                await Task.Delay(400 * attempt, ct).ConfigureAwait(false);
            }
        }

        return null;
    }

    private static HttpRequestMessage CreateNcertRequest(string url, long? rangeStart = null, long? rangeEnd = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36");
        req.Headers.Add("Referer", "https://ncert.nic.in/textbook.php");
        req.Headers.Add("Accept", "*/*");
        if (rangeStart.HasValue)
        {
            req.Headers.Range = new RangeHeaderValue(rangeStart.Value, rangeEnd);
        }
        return req;
    }

    private static bool IsHtmlContentType(MediaTypeHeaderValue? contentType) =>
        contentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true;

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    public Task DeleteBookAsync(NcertBookItem book)
    {
        string bookDir = Path.Combine(_libraryRoot, book.Code);
        try
        {
            if (Directory.Exists(bookDir))
            {
                Directory.Delete(bookDir, recursive: true);
            }
        }
        catch
        {
        }

        RunOnUIThread(() =>
        {
            book.IsDownloaded = false;
            book.PrimaryPdfPath = null;
            book.ClearChapters();
            book.DownloadStatusText = "Available to Download";
        });
        return Task.CompletedTask;
    }

    private static int ExtractChapterNumber(string fileName, int defaultIndex)
    {
        var match = Regex.Match(fileName, @"(\d+)\.pdf$", RegexOptions.IgnoreCase);
        if (match.Success && int.TryParse(match.Groups[1].Value, out int num))
        {
            return num;
        }

        return defaultIndex;
    }

    private static string FormatChapterTitle(NcertBookItem book, string fileName, int chNum)
    {
        if (fileName.Contains("ps", StringComparison.OrdinalIgnoreCase))
        {
            return "Prelims & Table of Contents";
        }

        if (fileName.Contains("an", StringComparison.OrdinalIgnoreCase))
        {
            return "Answers & Solutions";
        }

        var appMatch = Regex.Match(fileName, @"a(\d+)\.pdf$", RegexOptions.IgnoreCase);
        if (appMatch.Success)
        {
            return $"Appendix {appMatch.Groups[1].Value}";
        }

        return $"Chapter {chNum}";
    }
}
