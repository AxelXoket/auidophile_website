# Örnek veri akışı

[SampleFeed.Read](SampleFeed.cs) verilen saatten geriye doğru gözlem zamanları üretir. Her okuma aynı sıradan başlar. Ağ veya dosya erişimi gerekmez.

Kaynak model kodu, ilan türü ve varyant kimliği ayrı taşınır. Akış hata örneklerini de içerir. Kabul kararı yayın katmanına aittir.

[Akış testi](tests/FeedChecks.cs) sıra, zaman ve tekrar üretilebilirliği denetler. [Çalıştırma](../../README.md#katalog-denemesini-çalıştırma).

## Ürün fotoğrafları

[Onay kaydı](approved-photos.json) ürünün tam sürümünü, dosya özetini, gerçek piksel boyutlarını, lisansı ve kaynak bağlantılarını birlikte tutar. Bir fotoğrafı eklemeden önce ürünün kendisini, çekimin özgünlüğünü, kişisel bilgileri ve ticari kullanım koşullarını inceleyin. Aksesuar, yakın model, çizim ve sonradan büyütülmüş görsel kabul edilmez. Uzun kenar en az 1920, kısa kenar en az 1080 pikseldir. Portre ve kare çekimler bu iki koşulu da sağlamalıdır.

İlk kurulumda aşağıdaki PowerShell komutlarını proje kökünde çalıştırın. JPEG dosyaları yereldir ve Git kapsamı dışındadır. Mevcut dosyanın üzerine yazılmaz.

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

Yeni fotoğrafları onaylarken [dosya denetimini](verify_photos.py) Python ve Pillow ile çalıştırın. JPEG tümüyle çözülür. Boyut, GPS alanı ve dosya özeti denetlenir. API başlangıcında aynı SHA-256 ile eşleşmeyen dosyalar kullanıma açılmaz. Eksik görsel için API `photo: null` döndürür. Başka modelin görseli kullanılmaz.

AirPods Pro 3 fotoğrafı [Airpods Modell Pro 3](https://commons.wikimedia.org/wiki/File:Airpods_Modell_Pro_3.jpg), Burkhard Mücke, [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). Özgün JPEG değiştirilmeden sunulur. Görseli kullanan istemci fotoğrafçının adını, kaynak bağlantısını ve lisansı fotoğrafla birlikte göstermelidir.
