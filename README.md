# Kulaklık kataloğu

[Otomatik katalog yenileme](worker/README.md) onaylı ürün listelerini düzenli okur. Üreticiyi ve bağımsız kanıtı denetler, doğrulanan kulaklıkları ve güncel teklifleri yayınlar. Canlı kaynak tanımlı gelmez.

Yerel deneme, sentetik kulaklık ilanlarını doğrular ve salt okunur HTTP API üzerinden sunar. Fiyat, stok ve tarihler örnektir. Satın alma kararı için kullanmayın. [Ürün fotoğrafları](services/ingestion/README.md#ürün-fotoğrafları) için yalnızca incelenmiş özgün dosyalar kullanılır.

Kişisel katalog için [hesap servisi](services/accounts/README.md) ayrı çalışır. Google ile kayıt ücretsizdir. Kişisel katalog kalıcıdır. Yapay zekâ sohbeti ve derin araştırma Premium kapsamındadır. Bu işlemler henüz sağlayıcıya bağlı değildir.

## Katalog denemesini çalıştırma

Proje kökünde PowerShell açın. .NET SDK 10.0.405 ve Linux konteynerlerini çalıştıran Docker gerekir. [İlk kurulumda fotoğrafları hazırlayın](services/ingestion/README.md#ürün-fotoğrafları). PostgreSQL entegrasyon testi özgün dosyayı kullanır. Testler kendi içinde internetten fotoğraf indirmez.

```powershell
dotnet --version
docker pull postgres:18.7
dotnet restore tests/Checks.csproj --locked-mode -m:1
dotnet restore tests/postgres/PostgresTests.csproj --locked-mode -m:1
dotnet build tests/Checks.csproj --no-restore -m:1 -p:UseSharedCompilation=false
dotnet build tests/postgres/PostgresTests.csproj --no-restore -m:1 -p:UseSharedCompilation=false
dotnet tests/bin/Debug/net10.0/Checks.dll --photos
dotnet tests/postgres/bin/Debug/net10.0/PostgresTests.dll -noColor -reporter verbose
dotnet demo/bin/Debug/net10.0/Demo.dll --postgres
```

Sunucu yalnızca `127.0.0.1:5080` adresini dinler. İkinci bir PowerShell penceresinde aynı ilanı iki teslimat hedefiyle sorgulayın.

```powershell
$url = 'http://127.0.0.1:5080/api/v1/products/ananda-stealth/offers?lang=tr&market=DE&currency=EUR'
(Invoke-RestMethod "$url&shipTo=FR").data
(Invoke-RestMethod "$url&shipTo=TR").data
```

Fransa için toplam 515 EUR görünür. Türkiye için teslimat ve stok bilgisi eksik olduğundan toplam boş kalır. Teklifler gözlem anından 30 dakika sonra listeden kalkar. Örnekler açılışta bir dakika eskidir. Bu yüzden 29 dakika sonra güncel teklifler boşalır. Yenilemek için ilk pencerede Ctrl+C ile durdurup sunucuyu tekrar başlatın.

## Kod düzeni

| Dizin | Görev |
|---|---|
| [contracts](contracts/Catalog.cs) | Ortak veri tipleri ve [OpenAPI 3.1 sözleşmesi](contracts/public-api.yaml) |
| [ingestion](services/ingestion/README.md) | Gözlemleri sıralar ve özgün fotoğrafları denetler |
| [worker](worker/README.md) | Kaynaklardan toplama, kuyruktan yayın ve salt okunur API süreçlerini çalıştırır |
| [publication](services/publication/README.md) | Varyant, fiyat, kaynak izni ve olay sırasını kontrol eder |
| [accounts](services/accounts/README.md) | Google oturumu, kişisel katalog ve üyelik erişimini yönetir |
| [public-api](services/public-api/README.md) | Kataloğu, fiyatları ve karşılaştırmayı sunar |
| [demo](demo/Program.cs) | Üç bileşeni tek yerel süreçte birleştirir |
| [database](database/001_catalog.sql) | Şemalar, roller, yayın işlemi ve izinli okuma görünümü |
| [tests](tests/Program.cs) | Servislerin davranış testlerini çalıştırır |

## Sınırlar

Her PostgreSQL denemesi geçici bir konteyner, rastgele port ve ayrı rol parolaları oluşturur. Hazır veritabanına bağlanmaz. Normal kapanışta konteyner durur ve veriler silinir. Terminal zorla kesilirse konteyner açık kalabilir. Bu durumda Docker Desktop üzerinden yalnızca açılış kaydındaki kimlikle eşleşen denemeyi durdurun. Docker olmadan yalnız bellek içi veriyi görmek için son komutta `--demo` kullanın. Veritabanı hatasında uygulama kendiliğinden bellek moduna geçmez.

Bu ilk sürüm tüm katalog görünümünü tek işlemde değiştirir ve tek sorguda okur. Büyük katalog için sayfalama ve artımlı yayın gerekir. Katalog denemesi kimlik doğrulama sunmaz. Geçici veritabanı bağlantısı yalnız bu bilgisayarda çalışır ve TLS kullanmaz. Bu denemede üretim verisi, kalıcı hesap veya ödeme işlemi yoktur. Deneme uygulamasını internete açmayın.
