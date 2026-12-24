# Yenilikler

Bu dosyayı sürüm yayınlanırken bilgisayar okur (`scripts/release-notes.ps1`).
"Bu sürümde" listesi, uygulamadaki "Yeni güncelleme geldi" penceresinde "Şunlar eklendi"
altında aynen görünür. Bu yüzden teknik olmayan kısa cümleler yaz: en çok 8 satır, her
satır en çok 200 karakter. "Neler yapar" listesi yalnızca GitHub sayfasında görünür.

## Bu sürümde

- Açtığın anahtar yerinde kalıyor, menüde yalnızca açık olan sayfa işaretli, koruma kapanınca yeşil halka da sönüyor.
- Sayfalar boş görünmeden değişiyor, "Ayrıntılar"a basınca açılan bölüm ekrana kayıyor, küçük pencerede başlıklar ezilmiyor.
- Koruma kapanınca DNS ayarın eskisi gibi "otomatik"e dönüyor. Önceden o günkü modemin adresi sabit kalabiliyordu ve başka ağda siteler açılmayabiliyordu.
- Adres çubuğundan kopyaladığın bağlantı da listeye doğru ekleniyor; önceden eklenmiş hatalı adresler onarılıyor.
- "Windows açılışında başlat"ı kapatınca kapalı kalıyor; "Açılışta pencere gösterme" ayarı da bir sonraki açılışta uygulanıyor.
- Koruma beklenmedik şekilde kapanırsa uygulamayı kapatıp açmadan aynı düğmeden yeniden açabiliyorsun.
- Listelerde seçtiğin satır ve uygulamanın verdiği yanıtlar bir saniye sonra kaybolmuyor.
- Sosyal Erişim Deneyleri penceresi sadeleşti: neyin eksik olduğunu söylüyor, yalnızca o an işe yarayan düğmeleri gösteriyor.

## Neler yapar

- 14 atlatma yöntemi; ağa göre en hızlısı gerçek bağlantı testleriyle ölçülerek seçilir.
- Ağ değiştiğinde çalışan yöntem arka planda yeniden bulunur, düzenli denetimle doğrulanır.
- Yeni engelli siteler kendiliğinden ölçülüp listeye eklenir; liste arayüzden düzenlenebilir.
- Ping düşürme: "önce" ve "sonra" hattın doluyken ölçülür. Hat boşken ping'i sunucunun uzaklığı belirler; onu hiçbir program düşüremez.
- Vodafone Sınırsız Modu: ağ tercihleri ile IPv4/IPv6, DNS, RTT, kayıp, MTU ve en iyi çaba VPN tanılaması.
- Şifreli DNS: Cloudflare birincil, Google ve Quad9 yedek.
- Kapsam seçimi: yalnızca Discord, engelli site listesi, + tarayıcılar veya tüm sistem.
- Yönetici izni yalnızca bir kez istenir; Windows ile birlikte başlayabilir.
- Paket yolu ve DNS kurtarma bekçisi Rust ile yazıldı; az bellek ve işlemci kullanır.
- Kaldırma sırasında özgün NIC ve DNS ayarları geri yüklenir.
