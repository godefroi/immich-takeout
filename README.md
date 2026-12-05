# immich-takeout

Checks a Google Photos Takeout export against an [Immich](https://immich.app) server, then uploads whatever is missing. It works straight from the Takeout `.zip` files: nothing is extracted to disk, in either pass.

It's a single-file C# app, so there's no project to build.

## Requirements

- .NET 10 SDK or later (for `dotnet run <file>.cs`)
- An Immich API key with `asset.upload` permission (plus `asset.update` if you want live photos linked to stills already on the server). `find-dupes` needs `asset.read` and access to `GET /api/users/me`; `remove-dupes` also needs `asset.delete`.

## Usage

```powershell
$env:IMMICH_API_KEY = '<your key>'

# Pass 1: hash every file in the export and ask Immich which ones it already has.
dotnet run analyze-takeout.cs -- analyze https://immich.example.com results.csv takeout-001.zip takeout-002.zip

# Pass 2: upload the rows marked missing (rerunnable; Ctrl+C stops after the current file).
dotnet run analyze-takeout.cs -- upload https://immich.example.com results.csv
```

If the upload created lower-quality copies of photos Immich already had (see [Duplicates](#duplicates)), these work on the key owner's whole library and don't need the results CSV:

```powershell
# List them (read-only). Review dupes.csv; delete any line you want to keep.
dotnet run analyze-takeout.cs -- find-dupes https://immich.example.com dupes.csv

# Move the listed assets to Immich's trash.
dotnet run analyze-takeout.cs -- remove-dupes https://immich.example.com dupes.csv
```

Pass every part of a multi-part export to `analyze` in one run. Takeout sometimes puts a photo's `.json` sidecar in a different part from the photo itself.

`dotnet run analyze-takeout.cs -- selftest` checks the CSV and filename-matching logic without contacting a server.

## How it works

**analyze** computes a SHA1 of every file, except `.json` and `.html`, by reading it out of the zip. It sends the hashes in batches of 500 to `POST /api/assets/bulk-upload-check`, the endpoint the Immich CLI uses to detect duplicates. Because Takeout usually stores photos uncompressed inside the zip, the speed of this pass is set by how fast the disk can read.

**upload** sends each row that needs uploading straight from the zip to `POST /api/assets` and records the asset ID Immich returns. The CSV is saved every 25 files and again on exit (rewritten in full, then renamed into place), so a rerun continues where the last one stopped.

### The CSV

| Column | Meaning |
|---|---|
| `Status` | `present`, `missing`, `trashed`, `unsupported-format`, `uploaded`, `upload-failed`, `link-failed` |
| `Zip`, `Entry` | Which zip the file is in and its path inside that zip |
| `Size`, `Sha1` | Uncompressed size and hex SHA1 |
| `TakenAt` | Date sent to Immich as `fileCreatedAt` and `fileModifiedAt` |
| `DateSource` | `sidecar` (the Takeout `.json` `photoTakenTime`) or `zip` (the file's date inside the zip; used when no sidecar matched) |
| `AssetId` | Immich asset ID, when the file is on the server |
| `LivePair` | For live photos, the `Entry` of the other half of the pair |

`upload` handles the `missing`, `upload-failed` and `link-failed` rows. `trashed` means the file is in Immich's trash: restore it there, because uploading it again only returns the trashed asset as a duplicate.

### Dates

Takeout names a sidecar `<file>.json` or `<file>.supplemental-metadata.json`, and shortens the second form when the path gets long (for example `<file>.supplemen.json`). All of these are matched. Some sidecars don't follow the pattern, such as `IMG(1).jpg` → `IMG.jpg(1).json`; for those, the date stored in the zip is used instead and `DateSource` reads `zip`. My understanding is that Immich prefers the date in the file's own EXIF metadata and only falls back to this one when there isn't one, but that isn't verified.

### Live photos

A still and a video in the same folder with the same name (`IMG_1234.HEIC` + `IMG_1234.MOV`; stills can be `.heic`, `.heif`, `.jpg` or `.jpeg`, videos `.mov` or `.mp4`) are treated as a live photo. Paired videos are uploaded first. What happens next depends on what Immich already had:

| Still | Video | What `upload` does |
|---|---|---|
| missing | missing | Upload the video with `visibility=hidden`, then upload the still with `livePhotoVideoId` set to it |
| present | missing | Upload the video hidden, then `PUT /api/assets/{still}` with its `livePhotoVideoId` |
| missing | present | Upload the still linked to the existing video, then hide that video |

When both halves are already in Immich, they're left as they are.

Pixel motion photos carry their video inside the `.jpg`, which Immich handles on its own, so they need no pairing.

If an upload is interrupted between the two halves, the uploaded video stays hidden until the next `upload` run links it.

### Duplicates

If Google Photos backed up with Storage Saver, Takeout gives you recompressed JPEGs: same pixel dimensions and EXIF, lower quality, a different checksum. If Immich already had the originals (from the phone app, say), `upload` adds the Takeout copies alongside them.

**find-dupes** fetches every image from `POST /api/search/metadata` and keeps the ones owned by the key's user (`GET /api/users/me`), since the search also returns partners' photos. It groups them by original filename, EXIF width and height, and EXIF capture time; assets missing any of those never group. A group of exactly two with different file sizes is a duplicate, and the smaller one is listed for removal. It doesn't matter how or when either copy got into Immich. The output CSV has one row per duplicate: the asset to remove, the asset kept, the filename, the capture time, both sizes and `ThumbDistance`.

`ThumbDistance` is a gut check that the two really are the same picture. It compares the [thumbhash](https://evanw.github.io/thumbhash/) Immich stores for each asset, a ~25-byte blurred version of the image, by the RMS difference of its decoded colour coefficients. On one library, 1,099 Storage Saver pairs scored a median of 0.003 and at most 0.013 (the colour shift from Google's re-encode), while random pairs of photos scored a median of 0.044. Pairs above 0.02, or whose hashes couldn't be compared (left blank), are counted in the output. The CSV is sorted least similar first, so check the top rows in Immich before removing. It's informational only: nothing is filtered on it, and a burst shot a second apart would pass.

These groups are skipped and counted: `ambiguous` (three or more copies), `same-size` (equal or unknown sizes), `edited` (the smaller copy is an Immich edit) and `live-photo` (the smaller copy is a live photo still, and trashing it would strand its motion video). Only images are considered. Google's `-edited.jpg` copies have a different filename, so they never group with the original.

**remove-dupes** runs the same match against the library as it is now and sends the `RemoveAssetId` of every CSV row it still agrees with to `DELETE /api/assets` with `force=false`. The assets go to Immich's trash and can be restored from there until it's emptied. Rows it no longer agrees with, such as a kept copy that has since been deleted or a pair you edited by hand, are skipped and printed.

## Caveats

- Matching is by exact file contents (SHA1). If Immich got a photo some other way, for example from the phone app, Google's copy can differ: Storage Saver recompresses photos, and edits come out as separate `-edited` files. Those files will show as `missing`, and uploading them creates near-duplicates. Before uploading everything, test with a photo you know Immich already has; it should come back `present`.
- Uploads are sent with chunked encoding, because the file size inside the request can't be known before reading it out of the zip. A reverse proxy that refuses chunked request bodies will fail these uploads.
- Album membership, descriptions, favorites and locations from the sidecars aren't carried over.
- Edit the CSV with a text editor if you need to. Saving it from Excel can change how dates and numbers are written, and `upload` won't parse them.
