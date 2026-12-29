# Yenilikler

Bu dosyayı sürüm yayınlanırken bilgisayar okur (`scripts/release-notes.ps1`).
"Bu sürümde" listesi, uygulamadaki "Yeni güncelleme geldi" penceresinde "Şunlar eklendi"
altında aynen görünür. Bu yüzden teknik olmayan kısa cümleler yaz: en çok 8 satır, her
satır en çok 200 karakter. "Neler yapar" listesi yalnızca GitHub sayfasında görünür.

## Bu sürümde

- Şifreli DNS çalışırken kapanır ve DNS ayarın ilk denemede geri dönmezse uygulama kendiliğinden yeniden deniyor. Önceden internet kapalı kalabiliyordu.
- Koruma açılamadığında geri dönemeyen DNS ayarı artık unutulmuyor; korumayı kapatmak ya da uygulamadan çıkmak onu yeniden geri almayı deniyor.
- Ayarların artık daha sağlam: ani elektrik kesintisinde ya da virüs taraması dosyayı tutarken varsayılana dönme riski giderildi.
- Komut satırından verilen uzun komutlar (yöntem arama, korumayı açma, ping testi) yarıda kesilmiyor, sonucunu yazıyor.
- Düzenli denetim aralığını değiştirdiğinde yeni aralık bir dakika içinde geçerli oluyor. Önceden eski sürenin dolmasını bekliyordu.
- Gönderme sınırı testi, torrent gibi çok bağlantı açan programlar çalışırken de yeni bağlantıyı görebiliyor.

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
