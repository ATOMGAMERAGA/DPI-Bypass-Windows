# Yenilikler

Bu dosyayı sürüm yayınlanırken bilgisayar okur (`scripts/release-notes.ps1`).
"Bu sürümde" listesi, uygulamadaki "Yeni güncelleme geldi" penceresinde "Şunlar eklendi"
altında aynen görünür. Bu yüzden teknik olmayan kısa cümleler yaz: en çok 8 satır, her
satır en çok 200 karakter. "Neler yapar" listesi yalnızca GitHub sayfasında görünür.

## Bu sürümde

- Uygulama artık kendini güncelliyor: yeni sürüm çıkınca sorar, istersen indirip kurar ve yeniden açılır.
- Ping düşürme yeniden yapıldı: bir indirme ya da yükleme hattı doldurunca yükselen ping'i bütün bilgisayarda düşürür.
- Yöntem taraması yenilendi: bütün yöntemleri dener, en iyilerini gerçek bir indirmeyle ikişer kez karşılaştırır.
- Windows'un indirmeyi yavaşlatan bir ayarını bulur ve tek düğmeyle düzeltir.
- Pencere varsayılan olarak Windows 11'in Mica görünümünü kullanır. İstersen Ayarlar'dan değiştir.
- Koruma, güncel tarayıcıların iki pakete bölünen bağlantılarında da çalışır.
- Arayüz yenilendi: uygulamayla gelen yeni yazı tipi, daha okunaklı renkler, düzenli ayarlar ve tek tıklamayla açılan yardım.
- Yeni animasyonlar geldi. "Uygulama içi hareketi azalt" ayarı hepsini kapatır.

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
