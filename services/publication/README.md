# Katalog yayını

[CatalogPublisher.Apply](CatalogPublisher.cs) tek yazıcılı ve sıralı deneme akışını işler. Eksik sıra gelene kadar kontrol noktası ilerlemez. Saklanan bir gözlemin sıra numarası farklı içerikle tekrar gelirse çakışma döner. İlk doğrulamada elenen veya izni geri çekildiği için silinen bir gözlemin sırası tekrar geldiğinde kayıt dışlanır.

Aynı kaynak, varyant, pazar, hedef ve para birimindeki güncel teklif aynı gözlem zamanı için çelişirse güncel teklif ile ilgili geçmiş kaydı kaldırılır. Daha yeni bir gözlem gelene kadar o zamanın tekrarları engellenir. Bu kontrol bağımsız kaynakların doğruluğunu kanıtlamaz.

İzin değişince eski sürümden kalan kayıtlar yayıncının koleksiyonlarından çıkarılır. Yeni okumada süre tekrar kontrol edilir. Önceden dönen kopyalar kendiliğinden değişmez. Bellek içi yapı eşzamanlı yazma ve kalıcı saklama için kullanılamaz.

[Yayın testleri](tests/PublicationChecks.cs) sıra boşluğu, tekrar, geçersiz fiyat, aksesuar, çelişki, süre sınırı ve geri çekmeyi kapsar. [Çalıştırma](../../README.md#katalog-denemesini-çalıştırma).

[PostgresPublisher](PostgresPublisher.cs) güncel izin sürümünü ve katalog görünümünü ayrı veritabanı rolleriyle kaydeder. İki işlem aynı kontrol noktasını kilitler. Geçersiz yayın önceki görünümü değiştirmez. İptal edilmiş kaynağın satırları yeni bir görünüm yazılana kadar tablolarda kalabilir. [Okuma görünümü](../../database/001_catalog.sql) yeni isteklerde bu satırları hemen dışlar.
