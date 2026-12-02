// Checks a Google Photos Takeout against Immich by SHA1, then uploads whatever is missing.
//
//   $env:IMMICH_API_KEY = '...'
//   dotnet run analyze-takeout.cs -- analyze <immich-url> <results.csv> <takeout.zip> [more parts...]
//   dotnet run analyze-takeout.cs -- upload  <immich-url> <results.csv>
//   dotnet run analyze-takeout.cs -- selftest
//
// analyze streams every file out of the zip(s) to hash it; nothing is extracted to disk.
// upload streams each "missing" / "upload-failed" / "link-failed" row from its zip straight to
// Immich, linking live photo stills to their motion videos, and rewrites the CSV as it goes,
// so it can be stopped (Ctrl+C) and rerun. See README.md.
#:property PublishAot=false

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

if (args is ["selftest"]) { SelfTest(); return 0; }
if (args is not (["analyze", _, _, _, ..] or ["upload", _, _]))
{
    Console.Error.WriteLine("usage: analyze <immich-url> <results.csv> <takeout.zip>... | upload <immich-url> <results.csv> | selftest");
    return 2;
}
var apiKey = Environment.GetEnvironmentVariable("IMMICH_API_KEY");
if (string.IsNullOrEmpty(apiKey)) { Console.Error.WriteLine("Set the IMMICH_API_KEY environment variable."); return 2; }

using var http = new HttpClient { BaseAddress = new Uri(args[1].TrimEnd('/') + "/api/"), Timeout = TimeSpan.FromHours(1) };
http.DefaultRequestHeaders.Add("x-api-key", apiKey);
var csvPath = args[2];
var archives = new Dictionary<string, ZipArchive>(StringComparer.OrdinalIgnoreCase);
ZipArchive Open(string path) => archives.TryGetValue(path, out var a) ? a : archives[path] = ZipFile.OpenRead(path);

try { return args[0] == "analyze" ? await Analyze(args[3..]) : await Upload(); }
finally { foreach (var a in archives.Values) a.Dispose(); }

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

static List<Row> ReadCsv(string path)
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

    return records.Skip(1).Select((f, i) => f.Count == 9
        ? new Row
        {
            Status = f[0], Zip = f[1], Entry = f[2], Size = long.Parse(f[3], CultureInfo.InvariantCulture), Sha1 = f[4],
            TakenAt = DateTimeOffset.Parse(f[5], CultureInfo.InvariantCulture), DateSource = f[6], AssetId = f[7], LivePair = f[8],
        }
        : throw new FormatException($"{path}: record {i + 2} has {f.Count} fields, expected 9")).ToList();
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
