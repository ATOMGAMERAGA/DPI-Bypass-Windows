# Yenilikler

Bu dosyayı sürüm yayınlanırken bilgisayar okur (`scripts/release-notes.ps1`).
"Bu sürümde" listesi, uygulamadaki "Yeni güncelleme geldi" penceresinde "Şunlar eklendi"
altında aynen görünür. Bu yüzden teknik olmayan kısa cümleler yaz: en çok 8 satır, her
satır en çok 200 karakter. "Neler yapar" listesi yalnızca GitHub sayfasında görünür.

## Bu sürümde

- Kurulum ekranı baştan tasarlandı: klasik sihirbaz yerine tek tuşla kuran, ilerlemeyi yüzdeyle gösteren koyu bir pencere var.
- Bağlantın kopup geri geldiğinde ping düşürme ayarların yeniden uygulanıyor. Önceden uygulama aynı ağı tanıyıp hiçbir şey yapmayabiliyordu.
- Ağ değişirken yarıda kalan bir ping düşürme işlemi, sonraki işlemlerin hata vermesine artık yol açmıyor.
- Mobil hotspot denetimi, tek bir kayıp paket yüzünden IPv6 trafiğinin geçmediğini söylemiyor; üç kez deniyor.
- Ağ kartının özgün ayarlarını tutan kayıt, virüs taraması dosyayı kısa süre tuttuğunda da okunuyor.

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
