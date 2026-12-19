# Sample Ingestion and Product Photos

[SampleFeed.Read](SampleFeed.cs) generates observation times relative to the supplied clock. Each read starts from the same sequence and requires no network or file access.

The source model code, listing type, and variant ID remain separate. The feed includes invalid examples so the publication layer can decide which observations to accept.

The [feed checks](tests/FeedChecks.cs) cover sequence, timestamps, and repeatability. See [Verification](../../README.md#verification).

## Live Inputs

[DiscoverySources](DiscoverySources.cs) extracts private review candidates from two fixed directory feeds. See [directory discovery](../../worker/README.md#directory-discovery) for permissions, limits, and commands. [ProductFeed](ProductFeed.cs) separately validates approved [product lists](../../worker/README.md#supported-product-list). A directory record cannot substitute for manufacturer evidence or a seller quote.

## Product Photos

The [approval record](approved-photos.json) ties the exact product variant to the file digest, pixel dimensions, license, and source URLs. Before adding a photo, verify the product, the original capture, any personal information in the image, and the terms for commercial use. Reject accessories, nearby models, illustrations and files already enlarged by a supplier. Record separate approvals for distinct originals of the same exact variant. Confirm the model, color, visible fittings, source, photographer, license and applicable permissions for each file.

Prefer an available, permitted native Full HD original. Its long edge measures at least 1920 pixels and its short edge at least 1080, including portraits. Within each resolution group, rank by reviewed `Quality` (higher is better, default zero), pixel area and ascending SHA-256. Grade focus, unobstructed detail and faithful color. A larger presentation never improves its source's rank.

Only allow edits when the terms explicitly permit them. Record `EditAllowed: true` and grant the separate edit permission on the original. Prepare an optional [local presentation](../../worker/README.md#original-photo-import). Review the original and candidate side by side at full size. Reject changes to geometry, branding, color or hardware, invented detail, artifacts, incorrect orientation and any missing attribution. For an accepted result, add a `Presentation` object with `OriginalSha256`, `Sha256` and `Recipe` from the review output. Keep both files and the original's credit, dimensions, license and source. Check the license obligations for the modified work. Never approve a derivative as an original.

Run these PowerShell commands from the repository root on first setup. Original JPEG files stay local and outside Git. Existing files are verified without overwriting them.

```powershell
$folder = New-Item -ItemType Directory -Force -Path demo/originals
foreach ($entry in (Get-Content services/ingestion/approved-photos.json -Raw -Encoding UTF8 | ConvertFrom-Json)) {
    $file = Join-Path $folder.FullName ($entry.Sha256 + '.jpg')
    if (!(Test-Path -LiteralPath $file)) {
        curl.exe -fsS --proto '=https' --max-time 60 --max-filesize 16777216 --remove-on-error --user-agent 'CatalogPhotoReview/1.0' -o $file $entry.Original
        if ($LASTEXITCODE -ne 0) { throw 'Photo download failed' }
    }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.Sha256) { throw 'Photo digest mismatch' }
}
```

Use the [photo checker](verify_photos.py) with Python and Pillow before approving a new photo. Run `services/ingestion/verify_photos.py` with the project interpreter. Use `--directory` to check a separate review directory containing both files. It fully decodes approved JPEGs and checks dimensions, orientation, GPS metadata and SHA-256. Only upright sources without GPS tags are eligible. Keep originals in a trusted, read-only directory. Restrict changes to its parent directories as well. A digest verifies only the file contents.

Startup checks the JPEG frame and digest of each file up to 16 MiB and retains its metadata. A missing file, a changed length or a changed modification time hides the photo. The reader selects the next eligible source for that exact variant or returns `photo: null`. Each download checks the original again. A replacement with the same length and time can remain listed until the first failed digest check.

The [catalog reader](../../worker/README.md#original-photo-import) scans approved paths every ten seconds. A single scan runs at a time. Files that still match the recorded metadata keep their last verification unless a download detected a mismatch. The `Catalog.Ingestion.Photos` meter counts verification attempts in `catalog.photo.verifications`. A completed scan replaces the index for new requests. A missing or invalid original can return after a successful scan. The demo uses a fixed index and needs a restart.

The AirPods Pro 3 photo is [Airpods Modell Pro 3](https://commons.wikimedia.org/wiki/File:Airpods_Modell_Pro_3.jpg) by Burkhard Mücke, under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). The API serves the original JPEG without modification. Clients that use the photo must show the photographer's name, source link, and license with the image.
