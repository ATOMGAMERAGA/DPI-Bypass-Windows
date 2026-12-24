# Yenilikler

Bu dosyayı sürüm yayınlanırken bilgisayar okur (`scripts/release-notes.ps1`).
"Bu sürümde" listesi, uygulamadaki "Yeni güncelleme geldi" penceresinde "Şunlar eklendi"
altında aynen görünür. Bu yüzden teknik olmayan kısa cümleler yaz: en çok 8 satır, her
satır en çok 200 karakter. "Neler yapar" listesi yalnızca GitHub sayfasında görünür.

## Bu sürümde

- Açtığın anahtar yerinde kalıyor. Önceki sürümde açılıyor ama topuzu geri kayıp kapalı gibi görünüyordu.
- Menüde yalnızca açık olan sayfa işaretli. Önceki sayfaların mavi işareti yanık kalıyordu.
- Koruma kapanınca düğmenin çevresindeki yeşil halka da sönüyor.
- Sayfalardaki yazılar artık baştan sona kalın değil; tıkladığın yerlerde çerçeve kalmıyor.
- Sayfa değiştirirken ekran bir an boş kalmıyor, koyu temada pencere beyaz parlayarak açılmıyor.
- "Ayrıntılar"a basınca açılan bölüm ekrana kayıyor.
- Küçük pencerede "Günlük" sayfasının başlığı ezilmiyor; karşılama ekranındaki noktalar kaybolmuyor.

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
