# Sample Ingestion and Product Photos

[SampleFeed.Read](SampleFeed.cs) generates observation times relative to the supplied clock. Each read starts from the same sequence and requires no network or file access.

The source model code, listing type, and variant ID remain separate. The feed includes invalid examples so the publication layer can decide which observations to accept.

The [feed checks](tests/FeedChecks.cs) cover sequence, timestamps, and repeatability. See [Verification](../../README.md#verification).

## Live Inputs

[DiscoverySources](DiscoverySources.cs) extracts private review candidates from two fixed directory feeds. See [directory discovery](../../worker/README.md#directory-discovery) for permissions, limits, and commands. [ProductFeed](ProductFeed.cs) separately validates approved [product lists](../../worker/README.md#supported-product-list). A directory record cannot substitute for manufacturer evidence or a seller quote.

## Product Photos

The [approval record](approved-photos.json) ties the exact product variant to the file digest, pixel dimensions, license, and source URLs. Before adding a photo, verify the product, the original capture, any personal information in the image, and the terms for commercial use. Reject accessories, nearby models, illustrations, and upscaled images. The long edge must be at least 1920 pixels and the short edge at least 1080 pixels. Portrait and square images must meet both limits.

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

Use the [photo checker](verify_photos.py) with Python and Pillow before approving a new photo. It decodes the full JPEG and checks dimensions, GPS metadata, and the SHA-256 digest. Keep originals in a trusted, read-only directory. Restrict changes to its parent directories as well. A digest verifies only the file contents.

Startup verifies each original by streaming up to 16 MiB and retains its metadata. A missing file, a changed length or a changed modification time hides the photo. The API returns `photo: null` and never substitutes another model's photo. Each download checks the original again. A replacement with the same length and time can remain listed until the first failed digest check.

The [catalog reader](../../worker/README.md#original-photo-import) scans approved paths every ten seconds. A single scan runs at a time. Files that still match the recorded metadata keep their last verification unless a download detected a mismatch. The `Catalog.Ingestion.Photos` meter counts verification attempts in `catalog.photo.verifications`. A completed scan replaces the index for new requests. A missing or invalid original can return after a successful scan. The demo uses a fixed index and needs a restart.

The AirPods Pro 3 photo is [Airpods Modell Pro 3](https://commons.wikimedia.org/wiki/File:Airpods_Modell_Pro_3.jpg) by Burkhard Mücke, under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). The API serves the original JPEG without modification. Clients that use the photo must show the photographer's name, source link, and license with the image.
