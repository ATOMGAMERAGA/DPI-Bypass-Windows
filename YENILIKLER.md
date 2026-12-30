# Yenilikler

Bu dosyayı sürüm yayınlanırken bilgisayar okur (`scripts/release-notes.ps1`).
"Bu sürümde" listesi, uygulamadaki "Yeni güncelleme geldi" penceresinde "Şunlar eklendi"
altında aynen görünür. Bu yüzden teknik olmayan kısa cümleler yaz: en çok 8 satır, her
satır en çok 200 karakter. "Neler yapar" listesi yalnızca GitHub sayfasında görünür.

## Bu sürümde

- Ping düşürme baştan yazıldı: hattını boş bırakmadan ping'i indiriyor. İndirme hızından artık neredeyse hiç almıyor.
- Telefondan alınan internette ve Vodafone modunda ping düşürme artık hızı koruyarak çalışıyor.
- Ping için ağ kartının indirmeyi hızlandıran özelliği artık kapatılmıyor.
- "İnternet hızlandırma" programlarının bozduğu Windows hız ayarlarından daha fazlası bulunuyor ve tek düğmeyle düzeltiliyor.
- Sık girdiğin sitelerin adresi süresi dolmadan yenileniyor; sayfalar beklemeden açılıyor.
- Güncelleme penceresi baştan tasarlandı: yenilikler daha rahat okunuyor, indirme yüzdesi büyükçe görünüyor.
- Güncelleme kurulurken çıkan pencere de aynı yeni görünüme kavuştu.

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
