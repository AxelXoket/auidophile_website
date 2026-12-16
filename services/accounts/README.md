# Hesaplar ve kişisel katalog

[API sözleşmesi](../../contracts/accounts-api.yaml) hesap işlemlerini tanımlar. Her hesap için bir özel katalog tutulur. Misafirler genel kataloğu kullanır. Google ile ilk giriş ücretsiz hesap açar. Aynı Google kimliği sonraki girişlerde aynı kataloğa döner. E-posta, profil fotoğrafı ve Google erişim belirteci saklanmaz. Doğrulanmış sağlayıcı ve konu kimliğinin özeti kişisel veridir.

| İşlem | Misafir | Ücretsiz | Premium |
|---|---|---|---|
| Genel katalog ve geçici kıyas | Açık | Açık | Açık |
| Kişisel kataloğa ekleme, listeleme ve çıkarma | 401 | Açık | Açık |
| Sohbet, araştırma, araştırma akışı ve fiyat takibi | 401 | 403 | 503 |

503 bu işlemlerin henüz bağlı olmadığını gösterir. Ödeme, araştırma ve bildirim başlatılmaz. Premium hakkı her işlemde veritabanından okunur. Süre dolunca kayıtlı kulaklıklar korunur.

## Yerel doğrulama

[Kök dizindeki test komutları](../../README.md#katalog-denemesini-çalıştırma) gerçek HTTPS ve geçici PostgreSQL üzerinde [hesap testlerini](../../tests/postgres/AccountTests.cs) çalıştırır. [Yerel sağlayıcı](../../tests/postgres/AccountHost.cs) tek kullanımlık kod ve imzalı yanıt üretir. Google bağlantısı ve erişim bilgileri gerekmez.

## Ayrı servis

Katalog denemesinin geçici konteynerini kullanmayın. Kalıcı, ayrı bir PostgreSQL 18.7 ortamında [ilk şemayı](../../database/001_catalog.sql) bir kez, ardından [hesap şemasını](../../database/002_accounts.sql) uygulayın. İlk şema küme düzeyinde roller oluşturur. İkinci geçiş, doğrulanmış hesabı bulunmayan eski test kayıtları varsa veriyi silmeden durur. Uygulama rolü yalnız `catalog_account` üyesi olmalı. Yönetici yetkisi, BYPASSRLS ve şema değiştirme yetkisi vermeyin. Yayın süreci aynı veritabanındaki ürünleri besler. Hesap servisi yalnız yayımlanmış varyant kimliklerini görür.

1. [Google OpenID Connect](https://developers.google.com/identity/openid-connect/openid-connect) için web istemcisi oluşturun. Geri dönüş adresi, HTTPS kök adresinin sonuna `/auth/google/callback` eklenerek oluşturulur. Kök adreste yol veya sorgu bulunamaz.
2. Çalışma ortamında `ACCOUNT_ORIGIN`, `ACCOUNT_DATABASE`, `GOOGLE_CLIENT_ID` ve `GOOGLE_CLIENT_SECRET` değerlerini tanımlayın. Bağlantı metni ve istemci sırrını gizli değer deposundan verin. Uzak PostgreSQL için `SSL Mode=VerifyFull` gerekir. Kestrel HTTPS sertifikasını çalışma ortamında tanımlayın.
3. Kök dizinde aşağıdaki komutları çalıştırın. Katalog isteklerini ayrı genel servise yönlendirin. Hesap servisine gelen isteklerde dış HTTPS adresi ve Host korunmalıdır. Kimlik dönüşü sorgularını, çerezleri ve istek doğrulama belirteçlerini kaydetmeyin.

```powershell
dotnet restore services/accounts/Accounts.csproj --locked-mode
dotnet build services/accounts/Accounts.csproj --no-restore
dotnet services/accounts/bin/Debug/net10.0/Accounts.dll
```

## İstek akışı

- `GET /auth/google` giriş sürecini başlatır. Başarılı dönüş `GET /api/v1/me` adresine gider. Yanıt üyelik türünü ve istek doğrulama belirtecini içerir.
- Yazma isteklerinde aynı oturumun çerezleri ve `X-CSRF-Token` başlığı gerekir. Katalog kimliği ve üyelik türü istemciden alınmaz.
- `PUT /api/v1/collection/{id}` yayımlanmış bir varyantı ekler. Aynı ürün ikinci kez kaydedilmez. `GET /api/v1/collection` kişisel listeyi döndürür. Yayından kalkan bir kulaklık için `available` yanlış olur. `DELETE /api/v1/collection/{id}` bu kaydı da kaldırabilir.
- `POST /api/v1/logout` ilgili oturumu kapatır. `DELETE /api/v1/me` hesabı, tüm oturumları ve kişisel kataloğu kalıcı olarak siler.

## Dağıtım sınırı

Tek süreçte oturum çerezi en çok sekiz saat geçerlidir. Anahtarlar bellektedir. Süreç yeniden başladığında tekrar giriş gerekir. Koleksiyon PostgreSQL'de kalır. Hesap erişimi yalnız güvenilen veritabanı rolüne verilir. Oturum bağlamını bu servis kurar. Üretim açılışından önce gerçek Google dönüşü, çoklu süreç anahtar yönetimi, oturum temizliği, hız sınırları ve yedekten geri yükleme ayrıca doğrulanmalıdır.
