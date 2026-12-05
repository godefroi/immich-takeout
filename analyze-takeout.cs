// Checks a Google Photos Takeout against Immich by SHA1, then uploads whatever is missing.
//
//   $env:IMMICH_API_KEY = '...'
//   dotnet run analyze-takeout.cs -- analyze <immich-url> <results.csv> <takeout.zip> [more parts...]
//   dotnet run analyze-takeout.cs -- upload  <immich-url> <results.csv>
//   dotnet run analyze-takeout.cs -- find-dupes   <immich-url> <dupes.csv>
//   dotnet run analyze-takeout.cs -- remove-dupes <immich-url> <dupes.csv>
//   dotnet run analyze-takeout.cs -- selftest
//
// analyze streams every file out of the zip(s) to hash it; nothing is extracted to disk.
// upload streams each "missing" / "upload-failed" / "link-failed" row from its zip straight to
// Immich, linking live photo stills to their motion videos, and rewrites the CSV as it goes,
// so it can be stopped (Ctrl+C) and rerun.
// find-dupes looks through the key owner's Immich library for photos stored twice, once as a
// smaller recompressed copy (Storage Saver); remove-dupes moves the listed copies to the trash. See README.md.
#:property PublishAot=false

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

if (args is ["selftest"]) { SelfTest(); return 0; }
if (args is not (["analyze", _, _, _, ..] or ["upload" or "find-dupes" or "remove-dupes", _, _]))
{
    Console.Error.WriteLine("usage: analyze <immich-url> <results.csv> <takeout.zip>... | upload <immich-url> <results.csv>"
        + " | find-dupes <immich-url> <dupes.csv> | remove-dupes <immich-url> <dupes.csv> | selftest");
    return 2;
}
var apiKey = Environment.GetEnvironmentVariable("IMMICH_API_KEY");
if (string.IsNullOrEmpty(apiKey)) { Console.Error.WriteLine("Set the IMMICH_API_KEY environment variable."); return 2; }

using var http = new HttpClient { BaseAddress = new Uri(args[1].TrimEnd('/') + "/api/"), Timeout = TimeSpan.FromHours(1) };
http.DefaultRequestHeaders.Add("x-api-key", apiKey);
var csvPath = args[2];
// ThumbDistance above which find-dupes flags a pair for a look. Measured on 1,099 Storage Saver pairs:
// median 0.003, max 0.013. Random photo pairs from the same library: median 0.044, 1st percentile 0.022.
const double LooksDifferent = 0.02;
var archives = new Dictionary<string, ZipArchive>(StringComparer.OrdinalIgnoreCase);
ZipArchive Open(string path) => archives.TryGetValue(path, out var a) ? a : archives[path] = ZipFile.OpenRead(path);

try
{
    return args[0] switch
    {
        "analyze" => await Analyze(args[3..]),
        "upload" => await Upload(),
        "find-dupes" => await FindDupes(args[2]),
        _ => await RemoveDupes(args[2]),
    };
}
finally { foreach (var a in archives.Values) a.Dispose(); }

async Task<int> FindDupes(string dupesPath)
{
    var (dupes, skipped) = MatchDupes(await AllImages(), await MyId());
    // Least similar first (unknown distance counts as least similar), so the pairs worth eyeballing are at the top.
    dupes = dupes.OrderByDescending(d => double.IsNaN(d.ThumbDistance) ? double.MaxValue : d.ThumbDistance).ToList();
    using (var w = new StreamWriter(dupesPath, false, Encoding.UTF8))
    {
        w.WriteLine("RemoveAssetId,KeepAssetId,FileName,DateTimeOriginal,RemoveSize,KeepSize,ThumbDistance");
        foreach (var d in dupes)
            w.WriteLine(string.Join(',', new[] { d.RemoveId, d.KeepId, d.FileName, d.DateTimeOriginal, d.RemoveSize.ToString(CultureInfo.InvariantCulture),
                d.KeepSize.ToString(CultureInfo.InvariantCulture), double.IsNaN(d.ThumbDistance) ? "" : d.ThumbDistance.ToString("F4", CultureInfo.InvariantCulture) }.Select(Quote)));
    }
    Console.WriteLine($"{"duplicate",-20} {dupes.Count,8:N0} (written to {dupesPath})");
    foreach (var (reason, n) in skipped.OrderBy(s => s.Key)) Console.WriteLine($"{reason,-20} {n,8:N0} groups skipped");
    var different = dupes.Count(d => d.ThumbDistance > LooksDifferent);
    var unknown = dupes.Count(d => double.IsNaN(d.ThumbDistance));
    if (dupes.Count > 0 && different + unknown == 0)
        Console.WriteLine($"gut check: all pairs have matching thumbnails (worst distance {dupes[0].ThumbDistance:F4})");
    else if (different + unknown > 0)
        Console.WriteLine($"gut check: {different:N0} pairs have thumbnails that look different, {unknown:N0} couldn't be compared; they're at the top of {dupesPath}, check them in Immich");
    return 0;
}

async Task<int> RemoveDupes(string dupesPath)
{
    // Re-runs the match against the library as it is now and only trashes rows it still agrees with,
    // so a stale or hand-edited list can't trash a photo whose better copy is gone or was never there.
    var current = MatchDupes(await AllImages(), await MyId()).Item1.Select(d => (d.RemoveId, d.KeepId)).ToHashSet();
    var ids = new List<string>();
    foreach (var f in ParseCsv(dupesPath).Skip(1))
    {
        if (f.Count >= 2 && current.Contains((f[0], f[1]))) ids.Add(f[0]);
        else Console.Error.WriteLine($"skipped {string.Join(',', f)}: no longer a duplicate pair in Immich");
    }

    for (int i = 0; i < ids.Count; i += 100)
    {
        var batch = ids.Skip(i).Take(100).ToArray();
        using var req = new HttpRequestMessage(HttpMethod.Delete, "assets")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { ids = batch, force = false }), Encoding.UTF8, "application/json"),
        };
        using var resp = await http.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"delete assets: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        Console.Write($"\rtrashed {i + batch.Length}/{ids.Count}   ");
    }
    Console.WriteLine();
    return 0;
}

// search/metadata also returns partners' assets; only the key owner's own photos are candidates.
async Task<string> MyId() => (await http.GetFromJsonAsync<User>("users/me"))!.Id;

async Task<List<Asset>> AllImages()
{
    var all = new List<Asset>();
    for (int? page = 1; page != null;)
    {
        using var json = new StringContent(JsonSerializer.Serialize(new { page, size = 1000, type = "IMAGE", withExif = true }), Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync("search/metadata", json);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"search/metadata: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        var body = (await resp.Content.ReadFromJsonAsync<SearchResponse>())!.Assets;
        all.AddRange(body.Items);
        page = body.NextPage is { } next ? int.Parse(next, CultureInfo.InvariantCulture) : null;
        Console.Write($"\rfetched {all.Count:N0} images from Immich   ");
    }
    Console.WriteLine();
    return all;
}

// Two of the owner's photos are the same picture when they share original filename, EXIF dimensions and EXIF capture
// time (to the stored precision); checksums can't be compared, because Storage Saver re-encodes the JPEG. A group of
// exactly two with different sizes yields the smaller as the duplicate. Assets missing a key field never group, so
// EXIF-less screenshots can't pair up. Groups of three or more, or where the smaller copy is an Immich edit or a
// live photo still (trashing it would strand its motion video), are skipped and counted.
static (List<Dupe>, Dictionary<string, int>) MatchDupes(List<Asset> assets, string ownerId)
{
    static string? Key(Asset a) => a is { IsTrashed: false, ExifInfo: { ExifImageWidth: int w, ExifImageHeight: int h, DateTimeOriginal: string d } }
        ? $"{a.OriginalFileName}|{w}x{h}|{d}"
        : null;
    var dupes = new List<Dupe>();
    var skipped = new Dictionary<string, int>();
    foreach (var g in assets.Where(a => a.OwnerId == ownerId && Key(a) != null).GroupBy(a => Key(a)!).Where(g => g.Count() > 1))
    {
        var pair = g.OrderBy(a => a.ExifInfo!.FileSizeInByte ?? long.MaxValue).ToList();
        var reason = pair.Count > 2 ? "ambiguous"
            : !(pair[0].ExifInfo!.FileSizeInByte is long small && pair[1].ExifInfo!.FileSizeInByte is long big && small < big) ? "same-size"
            : pair[0].IsEdited ? "edited"
            : pair[0].LivePhotoVideoId != null ? "live-photo"
            : null;
        if (reason != null) skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
        else dupes.Add(new Dupe(pair[0].Id, pair[1].Id, pair[0].OriginalFileName, pair[0].ExifInfo!.DateTimeOriginal!, pair[0].ExifInfo!.FileSizeInByte!.Value,
            pair[1].ExifInfo!.FileSizeInByte!.Value, ThumbDistance(pair[0].Thumbhash, pair[1].Thumbhash)));
    }
    return (dupes, skipped);
}

// Gut check on a matched pair, from the thumbhash (https://evanw.github.io/thumbhash/) Immich already stores: the RMS
// difference of the decoded colour (LPQ) DCT coefficients, which tracks the blurred-thumbnail pixel difference.
// NaN when either hash is missing, malformed, or the two have different layouts.
static double ThumbDistance(string? a, string? b)
{
    var (x, y) = (ThumbCoefficients(a), ThumbCoefficients(b));
    if (x == null || y == null || x.Count != y.Count) return double.NaN;
    return Math.Sqrt(x.Zip(y, (p, q) => (p - q) * (p - q)).Sum() / x.Count);
}

// Follows thumbHashToRGBA in the reference implementation up to the point where it has the DC and AC coefficients.
static List<double>? ThumbCoefficients(string? b64)
{
    byte[] h;
    try { h = Convert.FromBase64String(b64 ?? ""); } catch (FormatException) { return null; }
    if (h.Length < 6) return null;
    int h24 = h[0] | h[1] << 8 | h[2] << 16, h16 = h[3] | h[4] << 8;
    bool alpha = h24 >> 23 != 0, landscape = h16 >> 15 != 0;
    int lx = Math.Max(3, landscape ? (alpha ? 5 : 7) : h16 & 7), ly = Math.Max(3, landscape ? h16 & 7 : (alpha ? 5 : 7));
    var c = new List<double> { (h24 & 63) / 63.0, ((h24 >> 6) & 63) / 31.5 - 1, ((h24 >> 12) & 63) / 31.5 - 1 };
    int start = alpha ? 6 : 5, n = 0;
    bool Channel(int nx, int ny, double scale)
    {
        for (int cy = 0; cy < ny; cy++)
            for (int cx = cy > 0 ? 0 : 1; cx * ny < nx * (ny - cy); cx++, n++)
            {
                if (start + (n >> 1) >= h.Length) return false;
                c.Add((((h[start + (n >> 1)] >> ((n & 1) << 2)) & 15) / 7.5 - 1) * scale);
            }
        return true;
    }
    return Channel(lx, ly, ((h24 >> 18) & 31) / 31.0)
        && Channel(3, 3, ((h16 >> 3) & 63) / 63.0 * 1.25)
        && Channel(3, 3, ((h16 >> 9) & 63) / 63.0 * 1.25) ? c : null;
}

async Task<int> Analyze(string[] zips)
{
    // Sidecars are indexed across all parts: Takeout can put a photo's .json in a different zip than the photo.
    var sidecars = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
    var rows = new List<Row>();
    foreach (var zip in zips)
    {
        var full = Path.GetFullPath(zip);
        foreach (var e in Open(full).Entries)
        {
            if (e.FullName.EndsWith('/')) continue;
            if (e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) sidecars.TryAdd(SidecarKey(e.FullName), e);
            else if (!e.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                rows.Add(new Row { Zip = full, Entry = e.FullName, Size = e.Length, Source = e });
        }
    }

    PairLivePhotos(rows);

    long total = rows.Sum(r => r.Size), done = 0;
    var sw = Stopwatch.StartNew();
    for (int i = 0; i < rows.Count; i++)
    {
        var r = rows[i];
        using (var s = r.Source!.Open()) r.Sha1 = Convert.ToHexStringLower(SHA1.HashData(s));
        (r.TakenAt, r.DateSource) = TakenAt(r.Source, sidecars);
        done += r.Size;
        if (i % 100 == 0 || i == rows.Count - 1)
            Console.Write($"\rhashed {i + 1}/{rows.Count} files, {done / 1_048_576:N0}/{total / 1_048_576:N0} MiB, {done / 1_048_576.0 / sw.Elapsed.TotalSeconds:N0} MiB/s   ");
    }
    Console.WriteLine();

    const int batchSize = 500;
    for (int i = 0; i < rows.Count; i += batchSize)
    {
        var batch = rows.Skip(i).Take(batchSize).Select((r, k) => new { id = (i + k).ToString(), checksum = r.Sha1 }).ToArray();
        // Buffered (not PostAsJsonAsync) so the request carries Content-Length instead of chunked encoding.
        using var json = new StringContent(JsonSerializer.Serialize(new { assets = batch }), Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync("assets/bulk-upload-check", json);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"bulk-upload-check: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        foreach (var res in (await resp.Content.ReadFromJsonAsync<CheckResponse>())!.Results)
        {
            var r = rows[int.Parse(res.Id)];
            r.AssetId = res.AssetId ?? "";
            r.Status = (res.Action, res.Reason) switch
            {
                ("accept", _) => "missing",
                (_, "duplicate") => res.IsTrashed == true ? "trashed" : "present",
                (_, var reason) => reason ?? "rejected",
            };
        }
    }

    WriteCsv(csvPath, rows);
    PrintSummary(rows);
    return 0;
}

async Task<int> Upload()
{
    var rows = ReadCsv(csvPath);
    var byEntry = new Dictionary<string, Row>(StringComparer.Ordinal);
    foreach (var r in rows) byEntry.TryAdd(r.Entry, r);
    // Paired motion videos go first, so their stills can be created already linked to them.
    var todo = rows.Where(r => r.Status is "missing" or "upload-failed" or "link-failed")
        .OrderBy(r => r.LivePair != "" && IsLiveVideo(r.Entry) ? 0 : 1)
        .ToList();
    var stop = false;
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop = true; Console.WriteLine("\nstopping after the current file..."); };

    int n = 0, failed = 0;
    try
    {
        foreach (var r in todo)
        {
            if (stop) break;
            var pair = r.LivePair != "" ? byEntry.GetValueOrDefault(r.LivePair) : null;
            var pairId = pair is { Status: "present" or "uploaded", AssetId: not "" } ? pair.AssetId : null;
            var isMotion = pair != null && IsLiveVideo(r.Entry);

            if (!await Send(r, hidden: isMotion, livePhotoVideoId: isMotion ? null : pairId))
                failed++;
            else if (pairId != null && isMotion && !await UpdateAsset(pairId, new { livePhotoVideoId = r.AssetId }))
            {
                failed++; // still was already in Immich: link it to the video just uploaded
                r.Status = "link-failed";
            }
            else if (pairId != null && !isMotion && pair!.Status == "present" && !await UpdateAsset(pairId, new { visibility = "hidden" }))
            {
                failed++; // video was already in Immich as its own timeline item: hide it now that the still owns it
                r.Status = "link-failed";
            }
            if (++n % 25 == 0) WriteCsv(csvPath, rows);
            Console.Write($"\rprocessed {n}/{todo.Count}   ");
        }
    }
    finally { WriteCsv(csvPath, rows); }

    Console.WriteLine();
    PrintSummary(rows);
    return failed == 0 ? 0 : 1;
}

async Task<bool> Send(Row r, bool hidden, string? livePhotoVideoId)
{
    var entry = Open(r.Zip).GetEntry(r.Entry) ?? throw new InvalidOperationException($"{r.Entry} not found in {r.Zip}");
    var name = Path.GetFileName(r.Entry);
    var data = new StreamContent(entry.Open());
    data.Headers.ContentLength = entry.Length;
    data.Headers.ContentType = new("application/octet-stream");
    var when = r.TakenAt.ToUniversalTime().ToString("O");
    using var form = new MultipartFormDataContent
    {
        { data, "assetData", name },
        { new StringContent(when), "fileCreatedAt" },
        { new StringContent(when), "fileModifiedAt" },
        { new StringContent(name), "filename" },
    };
    if (hidden) form.Add(new StringContent("hidden"), "visibility");
    if (livePhotoVideoId != null) form.Add(new StringContent(livePhotoVideoId), "livePhotoVideoId");

    using var resp = await http.PostAsync("assets", form);
    if (!resp.IsSuccessStatusCode)
    {
        r.Status = "upload-failed";
        Console.Error.WriteLine($"\n{r.Entry}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        return false;
    }
    var body = (await resp.Content.ReadFromJsonAsync<UploadResult>())!;
    r.Status = body.Status == "created" ? "uploaded" : "present";
    r.AssetId = body.Id;
    return true;
}

async Task<bool> UpdateAsset(string id, object changes)
{
    using var json = new StringContent(JsonSerializer.Serialize(changes), Encoding.UTF8, "application/json");
    using var resp = await http.PutAsync($"assets/{id}", json);
    if (!resp.IsSuccessStatusCode)
        Console.Error.WriteLine($"\nupdate asset {id}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
    return resp.IsSuccessStatusCode;
}

// Takeout exports an Apple live photo as siblings with the same name: IMG_1234.HEIC + IMG_1234.MOV.
// ponytail: same-name matching only; Pixel motion photos embed the video in the .jpg and need no pairing.
static void PairLivePhotos(List<Row> rows)
{
    var videos = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
    foreach (var r in rows)
        if (IsLiveVideo(r.Entry)) videos.TryAdd(Stem(r.Entry), r);
    foreach (var r in rows)
        if (IsLiveStill(r.Entry) && videos.TryGetValue(Stem(r.Entry), out var v) && v.LivePair == "")
            (r.LivePair, v.LivePair) = (v.Entry, r.Entry);

    static string Stem(string path) => path[..^Path.GetExtension(path).Length];
}

static bool IsLiveVideo(string path) => Path.GetExtension(path).ToLowerInvariant() is ".mov" or ".mp4";
static bool IsLiveStill(string path) => Path.GetExtension(path).ToLowerInvariant() is ".heic" or ".heif" or ".jpg" or ".jpeg";

// Prefers the sidecar's photoTakenTime; Immich uses EXIF dates over these when the file has them.
static (DateTimeOffset, string) TakenAt(ZipArchiveEntry e, Dictionary<string, ZipArchiveEntry> sidecars)
{
    if (sidecars.TryGetValue(e.FullName, out var json))
    {
        try
        {
            using var s = json.Open();
            using var doc = JsonDocument.Parse(s);
            if (doc.RootElement.TryGetProperty("photoTakenTime", out var t)
                && t.TryGetProperty("timestamp", out var ts)
                && long.TryParse(ts.GetString(), out var secs))
                return (DateTimeOffset.FromUnixTimeSeconds(secs), "sidecar");
        }
        catch (JsonException) { } // malformed sidecar: fall through to the zip timestamp, recorded as DateSource=zip
    }
    // ponytail: sidecars Takeout couldn't name predictably (e.g. "IMG(1).jpg" -> "IMG.jpg(1).json") fall back to the zip time.
    return (e.LastWriteTime, "zip");
}

// Takeout names sidecars "<file>.json" or "<file>.supplemental-metadata.json", and truncates that
// suffix when the path gets long ("<file>.supplemen.json", "<file>.s.json").
static string SidecarKey(string jsonPath)
{
    var stem = jsonPath[..^5];
    var dot = stem.LastIndexOf('.');
    return dot > 0 && dot < stem.Length - 1 && "supplemental-metadata".StartsWith(stem[(dot + 1)..], StringComparison.Ordinal)
        ? stem[..dot]
        : stem;
}

static void PrintSummary(List<Row> rows)
{
    foreach (var g in rows.GroupBy(r => r.Status).OrderBy(g => g.Key))
        Console.WriteLine($"{g.Key,-20} {g.Count(),8:N0} files {g.Sum(r => r.Size) / 1_048_576.0,10:N1} MiB");
}

static void WriteCsv(string path, List<Row> rows)
{
    // Write-then-rename so an interrupted write never leaves a truncated results file.
    var tmp = path + ".tmp";
    using (var w = new StreamWriter(tmp, false, Encoding.UTF8)) // BOM so Excel reads non-ASCII names correctly
    {
        w.WriteLine("Status,Zip,Entry,Size,Sha1,TakenAt,DateSource,AssetId,LivePair");
        foreach (var r in rows)
            w.WriteLine(string.Join(',', new[] { r.Status, r.Zip, r.Entry, r.Size.ToString(CultureInfo.InvariantCulture), r.Sha1, r.TakenAt.ToString("O"), r.DateSource, r.AssetId, r.LivePair }.Select(Quote)));
    }
    File.Move(tmp, path, overwrite: true);
}

static string Quote(string s) => s.IndexOfAny(['"', ',', '\n', '\r']) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";

static List<Row> ReadCsv(string path) =>
    ParseCsv(path).Skip(1).Select((f, i) => f.Count == 9
        ? new Row
        {
            Status = f[0], Zip = f[1], Entry = f[2], Size = long.Parse(f[3], CultureInfo.InvariantCulture), Sha1 = f[4],
            TakenAt = DateTimeOffset.Parse(f[5], CultureInfo.InvariantCulture), DateSource = f[6], AssetId = f[7], LivePair = f[8],
        }
        : throw new FormatException($"{path}: record {i + 2} has {f.Count} fields, expected 9")).ToList();

static List<List<string>> ParseCsv(string path)
{
    var text = File.ReadAllText(path);
    var records = new List<List<string>>();
    var rec = new List<string>();
    var field = new StringBuilder();
    var quoted = false;
    for (int i = 0; i < text.Length; i++)
    {
        var c = text[i];
        if (quoted)
        {
            if (c != '"') field.Append(c);
            else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
            else quoted = false;
        }
        else if (c == '"') quoted = true;
        else if (c == ',') { rec.Add(field.ToString()); field.Clear(); }
        else if (c == '\n') { rec.Add(field.ToString()); field.Clear(); records.Add(rec); rec = []; }
        else if (c != '\r') field.Append(c);
    }
    if (field.Length > 0 || rec.Count > 0) { rec.Add(field.ToString()); records.Add(rec); }
    return records;
}

static void SelfTest()
{
    var p = Path.GetTempFileName();
    var r = new Row { Status = "missing", Zip = @"C:\a,b.zip", Entry = "x/\"odd\", näme.jpg", Size = 5, Sha1 = "ab", TakenAt = DateTimeOffset.FromUnixTimeSeconds(1), DateSource = "sidecar" };
    WriteCsv(p, [r]);
    var back = ReadCsv(p).Single();
    File.Delete(p);
    Check(back.Entry == r.Entry && back.Zip == r.Zip && back.TakenAt == r.TakenAt && back.Size == 5 && back.Status == "missing", "csv round-trip");
    Check(SidecarKey("a/IMG_1.jpg.json") == "a/IMG_1.jpg", "plain sidecar");
    Check(SidecarKey("a/IMG_1.jpg.supplemental-metadata.json") == "a/IMG_1.jpg", "full suffix");
    Check(SidecarKey("a/IMG_1.jpg.supplemen.json") == "a/IMG_1.jpg", "truncated suffix");
    Check(SidecarKey("a/metadata.json") == "a/metadata", "album metadata");

    var live = new List<Row> { new() { Entry = "a/IMG_1.HEIC" }, new() { Entry = "a/IMG_1.MOV" }, new() { Entry = "a/IMG_2.jpg" }, new() { Entry = "b/IMG_2.mp4" } };
    PairLivePhotos(live);
    Check(live[0].LivePair == "a/IMG_1.MOV" && live[1].LivePair == "a/IMG_1.HEIC", "live pair");
    Check(live[2].LivePair == "" && live[3].LivePair == "", "no pair across folders");

    static Asset A(string id, string name, long? size, string? date = "2024-09-10T14:05:29.451+00:00", string owner = "me", int w = 3072,
        bool edited = false, string? live = null) =>
        new(id, owner, name, false, edited, live, new Exif(w, 4080, date, size));
    var (dupes, skipped) = MatchDupes(
    [
        A("new1", "a.jpg", 800_000), A("old1", "a.jpg", 2_000_000),                          // duplicate, smaller listed first
        A("old2", "b.jpg", 1_000_000), A("new2", "b.jpg", 1_000_000),                        // same size
        A("old3", "c.jpg", 2_000_000, date: null), A("new3", "c.jpg", 800_000, date: null),  // no EXIF date
        A("old4", "d.jpg", 2_000_000), A("old4b", "d.jpg", 2_000_000), A("new4", "d.jpg", 800_000), // three copies
        A("old5", "e.jpg", 2_000_000, owner: "partner"), A("new5", "e.jpg", 800_000),        // partner's copy
        A("old6", "f.jpg", 2_000_000, w: 4000), A("new6", "f.jpg", 800_000),                 // different dimensions
        A("old7", "g-edited.jpg", 2_000_000), A("new7", "g.jpg", 800_000),                   // different name
        A("old8", "h.jpg", 2_000_000), A("new8", "h.jpg", 800_000, edited: true),            // smaller is an Immich edit
        A("old9", "i.jpg", 2_000_000), A("new9", "i.jpg", 800_000, live: "vid9"),            // smaller is a live photo still
        A("old10", "j.jpg", null), A("new10", "j.jpg", 800_000),                             // size unknown
    ], "me");
    Check(dupes is [{ RemoveId: "new1", KeepId: "old1" }], "only the exact match is a duplicate");
    Check(skipped is { Count: 4 } && skipped["same-size"] == 2 && skipped["ambiguous"] == 1 && skipped["edited"] == 1 && skipped["live-photo"] == 1, "skip reasons");

    // Arbitrary bytes under a header that says portrait, no alpha, 3x7 luma: 14 luma + 2x5 chroma AC nibbles = 12 bytes after the 5-byte header.
    var th = new byte[17];
    new Random(1).NextBytes(th);
    th[2] &= 0x7f; th[4] &= 0x7f; th[3] = (byte)((th[3] & ~7) | 3);
    var near = (byte[])th.Clone(); near[16] ^= 0x10;   // lowest bit of the last chroma nibble
    var far = (byte[])th.Clone(); for (int i = 5; i < far.Length; i++) far[i] ^= 0x88;
    string B(byte[] b) => Convert.ToBase64String(b);
    Check(ThumbDistance(B(th), B(th)) == 0, "same hash");
    Check(ThumbDistance(B(th), B(near)) is > 0 and < LooksDifferent, "near hash");
    Check(ThumbDistance(B(th), B(far)) > LooksDifferent, "far hash");
    Check(double.IsNaN(ThumbDistance(B(th), B(th[..10]))) && double.IsNaN(ThumbDistance(null, B(th))) && double.IsNaN(ThumbDistance("!", B(th))), "unusable hash");
    Console.WriteLine("ok");

    static void Check(bool ok, string what) { if (!ok) throw new Exception("selftest failed: " + what); }
}

class Row
{
    public string Status = "", Zip = "", Entry = "", Sha1 = "", DateSource = "", AssetId = "", LivePair = "";
    public long Size;
    public DateTimeOffset TakenAt;
    public ZipArchiveEntry? Source;
}

record CheckResponse(List<CheckResult> Results);
record CheckResult(string Id, string Action, string? Reason, string? AssetId, bool? IsTrashed);
record UploadResult(string Id, string Status);
record SearchResponse(SearchPage Assets);
record SearchPage(List<Asset> Items, string? NextPage);
record Asset(string Id, string OwnerId, string OriginalFileName, bool IsTrashed, bool IsEdited, string? LivePhotoVideoId, Exif? ExifInfo, string? Thumbhash = null);
record User(string Id);
record Exif(int? ExifImageWidth, int? ExifImageHeight, string? DateTimeOriginal, long? FileSizeInByte);
record Dupe(string RemoveId, string KeepId, string FileName, string DateTimeOriginal, long RemoveSize, long KeepSize, double ThumbDistance);
