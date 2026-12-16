# Katalog API

[Sözleşmede](../../contracts/public-api.yaml) yer alan her işlem için dil, satıcı pazarı, teslimat hedefi ve para birimi ayrı gönderilir. Örnek bağlam `lang=tr&market=DE&shipTo=FR&currency=EUR`. Ülke ve para kodları biçim açısından doğrulanır. Veri bulunmayan bir bağlamda teklif listesi boştur. Kur dönüşümü yapılmaz.

- `GET /api/v1/products` ve `GET /api/v1/filters` aynı alandaki seçimleri birleştirir, farklı alanların kesişimini alır.
- `GET /api/v1/search?q=HE1K+Stealth` model kısaltmasını çözer. Tam eşleşme bulunamazsa tek harf hatası denenir. Rakamlar düzeltilmez. Örnek kaynağın arama izni olmadığı için sonuçlarda fiyat gizlenir. Model adları sabit katalogdan gelir.
- `GET /api/v1/products/{id}` varyantı verir. Alt yollar `offers`, `price-history` ve `measurements` şeklindedir. Ölçüm verisi henüz yoktur. Her teklif yerel, doğrulanmış ithalat veya diğer pazar sınıfını taşır.
- `POST /api/v1/comparisons` sıralı iki ile beş farklı kimlik bekler. Örnek gövde `{"ids":["s12-pro","he1000se"]}`. Seçim saklanmaz.

Tüm yanıtlarda ortak önbellek kapalıdır. Geçmiş kaydı uyarı üretemez. [HTTP testleri](tests/ApiChecks.cs) gerçek sunucuyu geçici bir yerel portta başlatır. [Çalıştırma](../../README.md#katalog-denemesini-çalıştırma).

Liste, arama, detay ve kıyas kayıtlarında `photo` alanı bulunur. Değer varsa `photo.url` aynı sunucudaki özgün JPEG yoludur. [Fotoğraf lisansını](../ingestion/README.md#ürün-fotoğrafları) ve kaynağı görünür tutun. Adres doğrudan çağrıldığında da güncel izin, model ve dosya özeti kontrol edilir. Eksik veya geri çekilmiş içerik 404 döndürür. Katalog görünümü okunamazsa 503 döner.
