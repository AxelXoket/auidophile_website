# Otomatik katalog yenileme

Sistem, onaylanmış HTTPS ürün listelerinden yeni kulaklıkları bulur. Bir üretici ve bağımsız bir kaynak aynı ürünü doğruladığında katalog kaydı otomatik açılır. Toplayıcı genel web araması yapmaz. Bu sürüm herkese açık satıcı sayfalarını, HTML veya sayfalara bölünmüş sonuçları işlemez. Canlı kaynak tanımlı gelmez.

## Yerel deneme

[Kök test komutlarını](../README.md#katalog-denemesini-çalıştırma) kullanın. [Veri testleri](../tests/postgres/RefreshTests.cs) yerel yanıtlarla üretici ve mağazayı canlandırır. [Komut testi](../tests/postgres/WorkerTests.cs) geçici PostgreSQL üzerinde ayrı süreçleri çalıştırır. İlk toplam 515 EUR, ikincisi 505 EUR olmalıdır. Sunucu açık kalmaz.

## Süreçler

Kalıcı test ortamında PostgreSQL 18.7 kullanın. Tek kümede [001](../database/001_catalog.sql), [002](../database/002_accounts.sql), [003](../database/003_refresh.sql) ve [004](../database/004_verified_catalog.sql) dosyalarını sırayla birer kez uygulayın. İlk iki geçiş uygulanmışsa 003 ile başlayın. Kurulum rolünün rol oluşturma yetkisi ve `catalog_migration` rolüne geçiş izni gerekir. 004 geçişi sırasında genel okuma görünümü aynı işlem içinde değiştirilir. Geçişler öncesi ayrı bir yedek alın.

Her süreç kendi oturum açma rolünü ve kendi `CATALOG_DATABASE` ortam değişkenini kullanır. Gizli değerleri kaynak dosyalarına koymayın. Uzak bağlantıda `SSL Mode=VerifyFull` kullanın. Okuma, toplama ve yayın için ayrı hesaplar oluşturun. Servis hesaplarına yönetici, şema değiştirme veya kaynak izni verme yetkisi tanımayın.

| Komut | Veritabanı rolü | İşlem |
|---|---|---|
| `collect` | `catalog_ingestion` | Sırası gelen kaynağı alır ve doğrulanmış biçimi kuyruğa yazar |
| `publish` | `catalog_projection` | Kaynak sürümünü ve yetkileri tekrar kontrol eder, görünümü günceller |
| `serve` | `catalog_reader` | Kataloğu yalnız yerel bağlantıda salt okunur sunar |

Proje kökünde derleyin. Son üç komutu ayrı süreçlerde ve ilgili rolün bağlantısıyla açın.

```powershell
dotnet restore worker/CatalogWorker.csproj --locked-mode
dotnet build worker/CatalogWorker.csproj --no-restore
dotnet worker/bin/Debug/net10.0/CatalogWorker.dll collect
dotnet worker/bin/Debug/net10.0/CatalogWorker.dll publish
dotnet worker/bin/Debug/net10.0/CatalogWorker.dll serve
```

`collect --once` veya `publish --once` en fazla bir işi çalıştırır. Hiç iş yoksa `idle` döner. Sürekli çalışmada iş yokken bir saniye, veritabanı hatasında beş saniye beklenir. İşçileri Ctrl+C ile durdurabilirsiniz. Veritabanı kalıcıysa yeniden başlatma bekleyen işleri silmez.

`serve` varsayılan olarak 127.0.0.1 üzerinde 5080 portunu dinler. `CATALOG_PORT=0` boş bir port seçer. İlk satırda dinleme adresi yazılır. `CATALOG_PHOTOS` yalnız [incelenmiş özgün fotoğrafların](../services/ingestion/README.md#ürün-fotoğrafları) klasörünü gösterir. Beslemenin görselleri otomatik onaylanmaz. Genel katalog API'si hesap oturumlarını işlemez.

## Kaynak onayı

Erişim, saklama, kamuya gösterim, arama ve ticari kullanım iznini ayrı doğrulayın. Bunların tümü bu bağlayıcıda zorunludur. Fiyat geçmişi ve bildirim ayrıca izin gerektirir. Sözleşme kaydına, kaynak köküne ve teslimat koşullarına operatör karar verir. Aynı tedarikçinin kopyalarına aynı kök kimliğini atayın. Bir kaynağın akışı tek marka, pazar, teslimat ülkesi ve para birimi içindir. Ayrı pazarlar için ayrı uçlar ve izin kayıtları kullanın.

Aşağıdaki örnek yalnız deneme veritabanı içindir. `.example` adresi gerçek besleme sağlamaz. Kusursuz görünen bir ürün belgesi bile tek başına izin oluşturmaz. Yetkili geçiş oturumunda önce izin, sonra kaynak kaydı açılır.

```sql
BEGIN;
SET LOCAL ROLE catalog_migration;
SELECT rights.change_grant('maker', 1, 1 | 4 | 32 | 64 | 128, now() + interval '1 hour');
INSERT INTO ingestion.feed
    (source, grant_version, endpoint, root_key, evidence_ref, manufacturer, brand,
     market, ship_to, currency, interval_seconds)
VALUES
    ('maker', 1, 'https://maker.example/catalog', 'factory', 'test-permission-1',
     true, 'Sample', 'DE', 'FR', 'EUR', 600);
COMMIT;
```

Bit değerleri [Usage](../contracts/Catalog.cs) ile tanımlıdır. Ticari kullanım izni gelire bağlı değildir. Geçmiş izni eklenirse ilgili kaynağın doğrulanmış fiyat örnekleri tutulur. Geçmiş izni yokken eski tekliflerin geri dönmesini önlemek için yalnız son fiyatın zamanı ve özeti sıralama amacıyla kalır. Kaynak kaydını yerinde farklı bir kurum veya amaç için değiştirmeyin. Eski izni iptal edip daha yüksek sürümle tekrar kaydedin.

## Desteklenen ürün listesi

Bu [ItemList](https://schema.org/ItemList) profili tek yanıtta tam liste bekler. [Product](https://schema.org/Product) alanları ve isteğe bağlı [Offer](https://schema.org/Offer) örneği aşağıdadır. `shipping`, `tax`, `deliveryConfirmed` ve UTC güncelleme zamanları bu bağlantının açık sözleşmesidir. Satıcı bunları desteklemiyorsa teslimat ve maliyet tahmin edilmez.

```json
{
  "@context": "https://schema.org",
  "@type": "ItemList",
  "dateModified": "2026-01-01T12:00:00Z",
  "numberOfItems": 1,
  "itemListElement": [{
    "@type": "Product",
    "gtin": "4006381333931",
    "mpn": "A1",
    "brand": { "name": "Sample" },
    "model": "Aurora 1",
    "category": "Over-Ear Headphones",
    "offers": {
      "@type": "Offer",
      "dateModified": "2026-01-01T11:59:00Z",
      "url": "https://shop.example/item",
      "priceCurrency": "EUR",
      "price": 500,
      "shipping": 15,
      "tax": 0,
      "inventoryLevel": { "value": 3 },
      "deliveryConfirmed": true
    }
  }]
}
```

- Bu mağaza örneğidir. Üretici yalnız ürün doğruluyorsa `offers` alanını çıkarır. Ürün sayfasının alan adı ilgili kaynakla eşleşmelidir. Bağlayıcı ürün bağlantısına gitmez.
- GTIN metindir. 8, 12, 13 veya 14 rakam ve doğru kontrol basamağı gerekir. Kısa yazımlar 14 haneye tamamlanır. Kontrol basamağı ürünün gerçekliğini ispatlamaz. Üretici ürün kodu, marka, model ve biçim de eşleşmelidir. `Over-Ear Headphones`, `In-Ear Headphones` ve `True Wireless Earbuds` desteklenir. Diğer kategoriler inceleme gerektirir.
- 2 MiB veya 2000 ürün sınırını aşan, boş, kısmi, yinelenmiş veya hatalı bir belge önceki anlık görüntünün üzerine yazılmaz. Bir kaynağın belgesinden çıkardığı ürün o kaynağın güncel kanıtını kaybeder. Bu sebeple sayfalı, değişiklik listesi niteliğinde veya karışık kategorili bir akış kaydedilmemelidir.
- Bir üreticiyle kök, alan adı ve normalleştirilmiş içerik özeti aynı anda farklı ikinci bir belge gerekir. Başlık veya sıralama değişikliği yeterli olmaz. İki bağımsız ancak aynı içerikteki liste de tek kanıt sayılır. Çelişki varsa ürün listelenmez. Kişisel katalog kaydı silinmez.

## Yenileme ve kesinti

Sunucu yalnız onaylı HTTPS adresine doğrudan erişir. Yönlendirme, çerez, vekil, özel ağ hedefleri ve sorgu parametreleri kabul edilmez. İlk sürüm genel IPv4 adresi gerektirir. Ürün zamanı kaynağın UTC gözlemidir. 304 aynı içeriği teyit eder, fiyat tarihini ilerletmez. 30 dakika yaşındaki teklifler güncel listeden çıkar. İki gün içinde doğrulanmayan kayıt kanıt olamaz.

Kaynak başına aynı anda tek indirme yapılır. İndirme sınırı 15 saniye, iş hakkı 45 saniyedir. Bekleme süresi dolan iş alınabilir. Önceki işçinin sonucu reddedilir. 429 ve 503 yanıtlarında Retry-After, kaynak aralığı ve artan gecikme arasından en uzun süre uygulanır. Tek bir eksik sıra başka kaynakları durdurmaz. Katalog yayını, fiyat örnekleri ve işin kuyruktan alınması tek işlemdedir.

Hak sürümü değiştiğinde ilgili kayıt, iddialar, bekleyen belge ve örnekler kaldırılır. Süresi dolan hak hemen görünümden düşer. Fiziksel temizliği toplayıcının sonraki turu yapar. Başarılı ürün yanıtında veya 304 üzerinde no-store alındığında kayıt kaldırılır. Eski kaynağın yeniden açılması ayrıca onay gerektirir.

Yetkili inceleme oturumunda fiyatları ve kimlik bilgilerini dökmeden izleyin.

```sql
SELECT source, status, failures, published, checked_at, next_at, lease_end
FROM ingestion.feed ORDER BY next_at;
SELECT source, revision, occurred_at FROM ingestion.outbox ORDER BY occurred_at;
SELECT c.id, count(*) AS claims FROM projection.live_claim c
WHERE NOT EXISTS (SELECT FROM projection.verified v WHERE v.id = c.id) GROUP BY c.id;
```

`invalid` biçim ve kapsamı, `conflict` aynı zamanlı farklı belgeyi, `older` zaman gerilemesini, `rejected` yayın öncesi doğrulama hatasını gösterir. Hatalı içerik kaydedilmez. İşçi günlükleri belge gövdesi ve erişim bilgilerini içermez. Operatör hatayı düzelttikten sonra zamanlayıcı yeni belgeyi yeniden dener.

## Sınırlar

Bu ilk bağlayıcı doğrulanmış kimlik ve fiyat toplar. Serbest metin, forum yorumları, ses karakteri, ölçümler ve görseller için ayrı kullanım ve doğrulama gerekir. Tüm katalog hâlâ her sorguda tek JSON görünümü olarak okunur. Büyük katalog, yüksek trafik ve kesintisiz üretim hedefleri ölçülmedi. Genel internete açmadan önce yük, geri yükleme ve dış ağ çıkış politikalarını ayrı sınayın.
