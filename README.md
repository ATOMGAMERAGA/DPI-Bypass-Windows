<div align="center">

<img src="assets/logo/dpibypass-256.png" width="128" alt="DPI Bypass" />

# DPI Bypass

**Türkiye'deki DPI (derin paket denetimi) engellerini aşan, ağ değiştiğinde
yöntemi kendiliğinden yeniden bulan Windows uygulaması.**

Discord başta olmak üzere HTTPS/HTTP bağlantılarını, ping ve ses trafiğine
dokunmadan çalışır hâle getirir. VPN değildir: trafik başka bir ülkeye çıkmaz.

Geliştirici: **Atom (@atomvyn)**

</div>

---

## Tek satırla kurulum

PowerShell'i açın ve şunu yapıştırın:

```powershell
irm https://raw.githubusercontent.com/ATOMGAMERAGA/DPI-Bypass-Windows/main/scripts/install.ps1 | iex
```

Betik son sürümü indirir, yayınlanan SHA256 listesiyle doğrular, sessizce kurar
ve uygulamayı açar. Yönetici hakkı gerekiyorsa kendisi yükseltilmiş bir pencere
açar.

**Aynı komut güncelleme komutudur.** Betik kurulu sürümü GitHub'daki son sürümle
karşılaştırır:

| Durum | Yapılan |
| --- | --- |
| GitHub'daki sürüm daha yeni | İndirilip doğrulanır, **eski kurulum kaldırılır**, yenisi kurulur. Ayarlarınız korunur |
| En güncel sürüm zaten kurulu | "Zaten en güncel sürüm kurulu" denir ve hiçbir şey indirilmez |
| Kurulu sürüm yayınlanandan yeni | Dokunulmaz (kendi derlemeniz olabilir) |

Aynı sürümü yeniden kurmak için komutu `-Force` ile çalıştırın:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/ATOMGAMERAGA/DPI-Bypass-Windows/main/scripts/install.ps1))) -Force
```

Kurulum dosyasını elle indirmeyi tercih ederseniz
[Releases](../../releases/latest) sayfasındaki
`DpiBypass-Setup-<sürüm>.exe` dosyasını çalıştırın. Kurulum istemeyenler için
aynı sayfada `DpiBypass-Portable-<sürüm>.zip` de bulunur.

## Güncelleme

Uygulama açılışta, pencere her açıldığında (en çok beş dakikada bir), bilgisayar uykudan
uyanınca ve açık kaldıkça yarım saatte bir GitHub'daki son sürüme bakar. Bağlantı yoksa
bir dakika sonra yeniden dener, sonra arayı on dakikaya kadar açar. Yenisi varsa "Yeni
güncelleme geldi" penceresi neler eklendiğini gösterir:

- **İndir ve kur** — dosya indirilir, yayındaki SHA256 özetiyle doğrulanır. Windows bir kez
  izin ister; "Evet" denince uygulama kapanır, küçük bir pencere kurulumun ilerlemesini
  gösterir ve yeni sürüm kendiliğinden açılır. Koruma açıksa yeniden açılır.
- **Şimdi değil** — aynı sürüm için bir daha sorulmaz. Üst çubuktaki "Güncellemeyi indir"
  düğmesi, istediğinizde kurabilmeniz için kalır.

Sormadan hiçbir şey indirilmez ve kurulmaz. Denetim **Ayarlar → Güncellemeler**
altından kapatılabilir; "Güncellemeleri kontrol et" düğmesi hemen bakar. Denetim, yayın
sayfasındaki küçük `update.json` dosyasını indirmekten ibarettir; bilgisayarınız hakkında
bir şey gönderilmez. Taşınabilir (zip) kopya kendini kurmaz, indirme sayfasını açar.

v1.1.0.178 ve öncesinde bu özellik yoktur; o sürümlerden bir kez elle güncellemek gerekir.

## Ne yapıyor?

Türkiye'de Discord gibi servisler DNS seviyesinde **ve** DPI seviyesinde
engellenir: TLS el sıkışmasının ilk paketindeki alan adı (SNI) okunur ve
bağlantı ya sıfırlanır ya da sessizce düşürülür. DPI Bypass bu iki katmanı
birlikte ele alır.

| Katman | Yapılan iş |
| --- | --- |
| **DNS** | Sorgular **DNS-over-HTTPS** ile taşınır: Cloudflare birincil, Google ve Quad9 yedek. Çözümleyicilere IP adresiyle bağlanıldığı için TLS içinde alan adı hiç gönderilmez; DNS trafiği alan adına göre süzülemez. Yanıtlar yerel olarak önbelleğe alınır. Bu sunucuların hiçbirine ulaşılamayan ağlarda internet kesilmesin diye ağın kendi sunucusuna sorulur; ulaşılınca şifreliye dönülür. |
| **DPI** | Bağlantının yalnızca **ilk mesajı** (TLS ClientHello ya da düz metin HTTP istek başlığı) çekirdek süzgeciyle yakalanır ve denetleyicinin akışı birleştirememesi için yeniden şekillendirilir. |
| **QUIC** | İsteğe bağlı olarak korunan programların yeni QUIC el sıkışmaları reddedilir; tarayıcı saniyeler içinde atlatma uygulanabilen TCP'ye döner. Kurulmuş QUIC oturumlarına dokunulmaz. |
| **Diğer trafik** | Hiç işlenmez. ICMP (ping), UDP, Discord ses trafiği ve indirme akışı çekirdek süzgecine girmez bile. (Ping düşürme açıkken ve hattınız doluyken büyük aktarım paketleri [akıllı kuyruktan](#akıllı-kuyruk) geçer; oyun ve ses paketleri yine geçmez.) |

### Atlatma yöntemleri

| Yöntem | Ne yapar |
| --- | --- |
| **Bölme** | Alan adının tam ortasından iki TCP parçasına ayırır; hiçbir paket düşmediği için ek gecikme getirmez |
| Ters sıralı bölme | Parçaları ters sırada gönderir |
| Sahte paket (düşük TTL) | Denetleyiciye zararsız bir el sıkışma gösterir; paket sunucuya varmadan TTL ile ölür |
| Sahte paket (geçersiz sıra no) | Sunucunun pencere dışı sayıp attığı bir kopya gönderir |
| Sahte paket (bozuk sağlama) | Sunucunun sağlama hatası nedeniyle attığı bir kopya gönderir |
| Üç parçalı bölme | İki noktadan keser |
| Bant dışı bayt | URG bayrağıyla tek bir bayt önden gönderir |
| HTTP başlık oyunları | `Host:` başlığının yazımını ve ayırıcı boşluğunu değiştirir |

Bu yöntemler kombinasyonlarıyla birlikte **14 hazır tarif** oluşturur
(`DpiBypass.exe strategies`).

Her tarifin ortak bir kuralı vardır: paketin **bayt sayısı değişmez**. Motor
yalnızca giden paketleri görür, dolayısıyla Windows'un TCP yığını kendi
gönderdiği bayt sayısını bilir. Bayt eklemek (örneğin ClientHello'yu birden çok
TLS kaydına bölmek, kayıt başına 5 bayt başlık ekler) sunucunun hiç
gönderilmemiş veriyi onaylamasına yol açar; Windows böyle bir onayı atar ve
bağlantı zaman aşımına kadar asılı kalır. Bu yüzden yeniden çerçeveleme yerine
yalnızca **yeniden bölme, sıralama ve yerinde bayt değişimi** kullanılır.

Güncel tarayıcıların ClientHello'su kuantum sonrası anahtar yüzünden yaklaşık
1,8 KB'tır ve **iki pakete** bölünür; uzantıların sırası da her bağlantıda
karıştırılır. Yakalanan 400 Chromium 159 el sıkışmasında, 1452 baytlık bölmeyle,
site adı bağlantıların %43'ünde ilk pakette tam olarak yoktu. Motor böyle bir ilk paketi ikincisi gelene
kadar (en çok 20 ms, normalde mikrosaniyeler) bekletir, ikisini birleştirir ve
tarifi bütününe uygular. İkinci parça gelmezse ilki tek başına gönderilir.

## Kendi kendine ayar bulması

Uygulama hangi yöntemin çalıştığını varsaymaz, **ölçer**:

1. Bulunduğunuz ağın kimliği çıkarılır (Wi-Fi adı, ağ geçidinin MAC adresi,
   bağlantı türü).
2. Operatör otomatik algılanır (ters DNS, Team Cymru üzerinden ASN ve ağ adı
   ipuçlarıyla) ve o operatöre uygun yöntem sıralaması seçilir.
3. Önce hiç dokunmadan denenir — ağ zaten engellemiyorsa hiçbir şey yapılmaz.
4. Aksi hâlde adaylar tek tek uygulanır ve gerekli hedeflerin tamamı bir kez
   denenir: **gerçek bir TLS el sıkışması**, sertifika doğrulamasıyla birlikte,
   böylece araya giren bir kutu "başarılı" sayılmaz. Bu eleme kısa süreli
   denemelerle yapılır; hiçbir yöntem geçemezse hepsi bir kez de sabırla denenir.
   Geçenler kısa listeye alınır (en çok dört aday).
5. Kısa listedeki adaylar **dönüşümlü** olarak ölçülür: her turda her aday bir
   kez kurulur ve küçük bir hedef kümesinin (`discord.com`,
   `gateway.discord.gg`, `cdn.discordapp.com`) tamamı denenir. Dönüşümlü
   ölçüm, ağın tarama sırasında değişmesinin (Wi-Fi geçişi, başka bir indirme)
   tek bir adayın hanesine yazılmasını engeller. Her ölçüm; DNS çözümleme,
   TCP bağlanma ve TLS el sıkışma sürelerini **ayrı ayrı** kaydeder.
6. Seçim sırası: **erişim → kararlılık → hız → bağlanma süresi**.
   - Gerekli hedeflerin tamamına ulaşamayan aday elenir; bir hedefin açık
     olması ağın açık olduğu anlamına gelmez.
   - Denemelerinin beşte birinden fazlası başarısız olan aday elenir.
   - Hız ölçüldüyse, iki ölçümünün de öndekinin gerisinde kaldığı açık olan aday
     elenir. Tek bir ölçümün dalgalanması eleme nedeni sayılmaz.
   - Yöntemleri birbirinden ayıran şey el sıkışmadır, ona bakılır: hedeflerin
     ortanca el sıkışma süreleri karşılaştırılır. Birbirine çok yakın (3 ms ya da
     %8) adaylarda daha az hata veren, sonra bağlantıya daha az fazladan paket
     ekleyen, sonra daha az dalgalanan kazanır.
7. Mevcut profil çalışıyorsa, yeni aday **hem mutlak (3 ms) hem oransal (%8)**
   olarak anlamlı biçimde daha iyi olmadıkça değiştirilmez; ayrıca çalışan bir
   profil 10 dakika boyunca korunur. Sonuçları birbirine yakın iki profil
   arasında sürekli geçiş yapmak her seferinde bir yeniden bağlanma demektir.

**Siz istediğinizde tarama daha titizdir.** "Yöntem" sayfasındaki düğmeler
yöntemlerin hepsini dener ve kısa listeyi daha çok tur ölçer; kullandığınız yöntem
de her zaman karşılaştırmaya girer.

**Hız ölçümü varsayılan olarak kapalıdır**, çünkü kendiliğinden çalışan bir tarama
mobil kotanızı harcamamalıdır. **Hızı da ölçerek tara** düğmesi bunu bir kez yapar:
en iyi üç aday, dört bağlantıyla gerçek bir indirme üzerinde, ters sırayla ikişer
kez ölçülür. En fazla 48 MB kullanır, yavaş hatta daha az. İndirme Discord'un kendi
sunucusundan yapılır; yani ölçülen şey yöntemin gerçekten uygulandığı trafiktir. Aynı
sayfadaki anahtar bunu kalıcı tercih yapar. Kapalıyken sonuç **"hız testi
yapılmadı"** der.

Uygulama, seçilen profilin yanında **gerekçeyi, ölçüm zamanını ve doğrulama
düzeyini** gösterir; elenen adaylar ve eleme nedenleri de listelenir.

**Bağlantı yokken tarama yapılmaz.** Bir el sıkışmanın ortada kesilmesi ya da
başkasının sertifikası bir engelleme belirtisidir; DNS hatası veya hiç
tamamlanmayan bir bağlantı ise kablonun takılı olmadığı anlamına gelir ve
hiçbir aşma yöntemi bunu düzeltmez. Üst üste üç aday engelleme belirtisi
olmadan başarısız olursa tarama durur ve bunu söyler.

**Ağ değiştiğinde** (örneğin `atom` adlı ağdan `atoms hotspot` adlı ağa
geçtiğinizde) bu arka planda kendiliğinden yeniden çalışır. O ağ daha önce
görüldüyse kayıtlı yöntem önce denenir; hâlâ çalışıyorsa saniyeler içinde hazır
olur, çalışmıyorsa yeni bir arama başlar.

Ayrıca **düzenli denetim** (varsayılan 30 dakika) seçili yöntemi yeniden sınar;
operatör kural değiştirdiğinde yeni bir arama kendiliğinden başlar.

Desteklenen operatör profilleri: Türk Telekom (Mobil / Evde İnternet /
Hotspot), Redbox, Turkcell (Mobil / Superonline / Superbox / Hotspot),
Vodafone (Mobil / Evde İnternet / Hotspot), TurkNet ve "Diğer / Bilinmiyor".

## Kesintiye karşı kendini toparlaması

Bir masaüstü uygulamasının en kötü davranışı, çalıştığını söylerken çalışmıyor
olmasıdır. Uygulamanın koruma yapan parçaları kendi iş parçacıklarında çalışır
ve bir sürücü hatası, bir bağdaştırıcı sıfırlanması ya da uykudan dönüş bunları
sessizce durdurabilir. Bunların hepsi artık **15 saniyede bir denetlenir** ve
kendiliğinden yeniden kurulur:

| Parça | Durursa ne olurdu | Ne yapılıyor |
| --- | --- | --- |
| **Paket süzgeci** | Trafik korumasız akar, pencere "Koruma etkin" demeye devam eder | Süzgeç yeniden açılır; açılana kadar başlıkta **"Koruma duraklatıldı, yeniden açılıyor"** yazar |
| **Süreç eşlemesi** | Hiçbir bağlantının sahibi bilinemez, "Yalnızca Discord" kipi hiçbir şeyi korumaz | Dinleyici yeniden kurulur |
| **Yerel DNS sunucusu** | Bağdaştırıcılar 127.0.0.1'e baktığı için makinede **hiçbir ad çözülmez** | Yeniden kurulur; kurulamazsa şifreli DNS bırakılır ve ağın kendi çözümleyicileri geri yüklenir |
| **Vodafone TTL kuralı** | Hotspot bağlantısı çalışmayı bırakır | Kural yeniden uygulanır |

Yeniden deneme aralığı her başarısız denemede iki katına çıkar (15 sn → 5 dk
tavan) ve parça bir süre ayakta kaldığında geçmişi unutulur. Böylece açılmayan
bir sürücü saniyede birkaç kez zorlanmaz, kısa süre takılan bir sürücü de
saatlerce kapalı bırakılmaz.

Ayrıca:

- **Geçici sürücü hataları artık korumayı düşürmez.** Wi-Fi ağları arasında
  geçerken bir an kaybolan yol yüzünden reddedilen tek bir paket, eskiden bütün
  süzgecin oturum boyunca kapanmasına yol açabiliyordu. Artık o paket düşürülür
  (TCP zaten yeniden gönderir); yalnızca üst üste gelen kalıcı hatalar süzgeci
  kapatır.
- **Okuyucusu ölen bir süzgeç yenisiyle değiştirilir.** Hiç okuyucu kalmazsa
  süzgeç serbest bırakılır: koruma kaybolur ama internet akmaya devam eder.
- **Uykudan dönüş algılanır.** Windows'un uyanma bildirimi (ve bildirim
  gelmezse geciken sağlık denetimi) şifreli DNS bağlantı havuzunu tazeler, ad
  önbelleğini boşaltır ve ağı yeniden yoklar. Uyandıktan sonraki ilk aramanın
  ölü bir bağlantıda zaman aşımını beklemesi bu yüzden olmuyor.
- **Bir çözümleyici yanıt vermezse beklenmez.** Sorgu 400 ms içinde
  yanıtlanmazsa sıradaki çözümleyici de paralel olarak denenir ve ilk geçerli
  yanıt kullanılır. Çalışan bir bağlantıda bu süre hiç dolmaz, yani fazladan
  tek bir istek bile gitmez.
- **Çözümleyicilerin hepsi erişilemezse** süresi dolmuş önbellek yanıtı
  (en fazla 1 saat) verilir. Biraz eski bir adres, çözülemeyen bir addan
  iyidir — çözülemeyen ad kullanıcı için "internet gitti" demektir.

## Her sitede çalışması

- Yerleşik listede Discord'un tüm alan adları ve Türkiye'de DPI ile
  engellendiği bilinen diğer adresler vardır.
- **Otomatik keşif:** açtığınız yeni bir alan adı, atlatmasız açılmayıp
  atlatmayla açılıyorsa sessizce sınanır ve kalıcı olarak listeye eklenir.
  Ölçümün atlatmasız ayağı yalnızca **ölçümün kendi bağlantısına** uygulanır:
  aynı siteyi o sırada tarayıcınızda açıyorsanız sizin bağlantınız korunmaya
  devam eder, diğer bağlantıların koruması da bir an bile düşmez.
- **Siteler** sekmesinden dilediğiniz alan adını elle ekleyebilir, yerleşik
  listeden çıkarabilirsiniz. Alt alan adları kendiliğinden kapsanır.

## Neyin korunacağını siz seçiyorsunuz

Arayüzdeki **Neler korunsun** sekmesinde dört seçenek var:

- **Yalnızca Discord** — sadece Discord uygulamasının trafiği ve Discord alan
  adları. Sisteme etkisi en düşük seçenek. Kurulu Discord sürümleri (kararlı,
  PTB, Canary, Microsoft Store) otomatik algılanır ve trafik, paketi açan
  sürecin kimliğine göre eşleştirilir.
- **Discord ve engelli siteler (önerilen)** — yerleşik, öğrenilen ve elle eklenen tüm
  alan adları, hangi program açarsa açsın korunur.
- **Engelli siteler + tarayıcılar** — buna ek olarak kurulu tarayıcılardaki tüm
  siteler.
- **Tüm sistem** — bilgisayardaki bütün programlar.

## Vodafone Sınırsız Modu

**DNS ve ayarlar → Vodafone Sınırsız Modu** kartı iki işi bir arada yapar:
kaydettiğiniz ağlarda **giden paketlerin TTL değerini düzeltir**, ve aynı
bağlantıyı **kalıcı ağ ayarı değiştirmeden** inceler.

### Ne yapıyor

Operatör, paylaşımı paketin TTL değerinden anlar: telefonun kendi trafiği 64 ile
ulaşırken, paylaşılan bağlantıdan gelen paket telefonda bir kez yönlendirildiği
için 63 olarak varır. Mod açıkken giden paketler **65** ile yollanır; telefon bir
düşürünce operatöre tam **64** gider. Linux sürümü aynı işi nftables ile yapar
(`src/dpibypass/vodafone.py`), Windows sürümü WinDivert ile yapar — sayılar ve
davranış aynıdır.

Üç koşul birden gerekir, aksi hâlde kural kurulmaz veya kaldırılır:

1. mod açık,
2. bulunduğunuz ağ **kayıtlı ağlar** listesinde,
3. bağdaştırıcı belirlenebiliyor.

Ev Wi-Fi'ına geçtiğinizde kural kendiliğinden kalkar — kimsenin hop saymadığı bir
ağda TTL yeniden yazmak trafiğinizi değiştirir ve size bir şey kazandırmaz.

Kural **çekirdekte kalıcı bir ayar bırakmaz**: modu kapattığınızda, ağ
değiştirdiğinizde ya da uygulama kapandığında kaldırılır. Windows'ta
**yönetici hakkı** ve **WinDivert sürücüsü** gerekir; ikisinden biri yoksa kart
"Aktif" demez, kuralın neden kurulamadığını yazar.

**Maliyeti.** TTL'i kullanıcı alanından yeniden yazmanın tek yolu paketi görmektir:
mod etkinken **yalnızca o bağdaştırıcının** giden paketleri kullanıcı alanına
kopyalanıp geri gönderilir. Kural bu yüzden tek bir bağdaştırıcıya ve elle
kaydettiğiniz ağlara sınırlıdır, ve bu iki koşuldan biri bozulur bozulmaz
kaldırılır. Gelen trafik hiç görülmez.

**Atlatma yöntemleri korunur.** Sahte paket yöntemleri kasıtlı olarak 3-8 gibi
düşük TTL kullanır ve paketin erken ölmesi *yöntemin kendisidir*. Bu yüzden
yalnızca TTL'i **32'nin (koruma eşiği) üstünde** olan paketler yeniden yazılır;
bir yöntem bu eşiği geçerse derleme testte kırılır.

**Giden IPv6.** Telefon paylaşım yaparken bilgisayara ayrı bir genel IPv6 adresi
verir; TTL ne olursa olsun operatör aynı aboneden iki farklı kaynak görür. Bu
yüzden mod etkinken paylaşılan bağdaştırıcıda giden IPv6 varsayılan olarak
düşürülür. Karttan kapatılabilir.

**Ama "giden IPv6'yı düşür", "her IPv6 paketini düşür" demek değildir.** Ölçüt
paketin **telefondan çıkıp çıkmadığıdır**, çünkü operatöre ikinci bir kaynak
gösterebilen tek şey odur:

- **Bağlantı yerel trafiği** — `fe80::/10` ve arayüz/bağlantı kapsamlı çok
  noktaya yayın hedefleri. Komşu keşfi, yönlendirici isteği, MLD ve DHCPv6
  buradadır; tanımı gereği telefonda durur, dolayısıyla hiçbir şey sızdırmaz.
  Bunlar **olduğu gibi** iletilir: RFC 4861 komşu keşfi paketlerini hop limiti
  255 değilse aldırmadan attırır, o yüzden hop limitleri de yeniden yazılmaz.
- **Ad çözümleme** — UDP/TCP 53 ve 853. Operatöre ulaşabilen tek muafiyettir ve
  bilinçlidir; hop limiti diğer paketler gibi yeniden yazılır.

Geri kalan her şey — paylaşımı asıl belli edecek olağan trafik — düşürülmeye
devam eder.

Bu ayrım bir hatanın sonucudur. Telefon, yönlendirici duyurularında bilgisayara
**IPv6 DNS sunucuları** verir ve Windows bunları aynı bağdaştırıcıdaki IPv4
sunuculardan **önce** sorar. Her giden IPv6 paketi düşürüldüğünde bu sorular
yanıtsız da kalmıyordu, reddedilmiyordu da: kayboluyorlardı. Sonuç, IPv4
bağlantısı kusursuz çalışırken **tek bir adın çözülemediği** bir makineydi —
kartta "İnternet erişimi: Çalışıyor · Ad çözümleme: Ad çözülemiyor". Uygulama
yerel şifreli DNS sunucusu `::1` üzerinde dinleyebiliyorsa IPv6 DNS buraya
yönlendirilir. Dinleyemiyorsa veya genel DNS kipinde IPv6 düşürülüyorsa
**IPv6 DNS listesi açıkça temizlenir**; eski hotspot adresleri yerinde bırakılmaz.
Özgün ayarlar kurtarma dosyasında korunur. Aynı Wi-Fi bağdaştırıcısıyla başka
bir hotspota geçildiğinde de DNS yeniden uygulanır ve tanılama bu işlemden
sonra başlar. "Bağlantıyı kontrol et" düğmesi de uygulamanın DNS ayarlarını
yenileyerek ölçer. Sistem DNS kipi seçiliyse ağın ayarlarına dokunulmaz.

**Minecraft Java el sıkışması.** Denetleyici, oyunun ilk paketindeki sunucu
adını okuyup bağlantıyı sessizce düşürebiliyor. Mod etkinken bu paket, akışa ve
sıra numaralarına dokunulmadan **4 baytlık bir önek** ile kalanı olarak iki TCP
parçasına bölünür. Bölme, oyuna girişi başlatan **iki** el sıkışmanın ikisine de
uygulanır:

- **Giriş** (next state 2) — sunucuyu kendiniz seçtiğinizde gönderilen el sıkışma.
- **Aktarım** (next state 3) — 1.20.5 ile gelen aktarma paketini alan istemcinin,
  sunucu sizi başka bir sunucuya devrettiğinde **yeni bir bağlantı** açıp
  gönderdiği el sıkışma. Girişten tek bir bayt farklıdır, dolayısıyla
  denetleyici için ikisi aynı pakettir.

İkincisi kapsam dışındayken oyuna giriliyor ama lobiden oyuna geçerken ekran
**"Transferring to new server"** üzerinde kalıyordu: bağlantı kuruluyor, bölünmemiş
el sıkışma düşürülüyor ve istemci hiç gelmeyecek yanıtı bekliyordu. Sunucu listesi
sorguları (next state 1) bir giriş olmadığı ve liste açıkken sürekli gönderildiği
için bilerek bölünmez. Günlükte hangisinin işlendiğini `Minecraft Java login
handshake segmented` ve `Minecraft Java transfer handshake segmented` satırları
söyler; her tür için bir kez yazılır.

### Tanılama

Kartı açtığınızda bağlı olduğunuz ağı, modun bu ağdaki durumunu ve tek bir
**"Bağlantıyı kontrol et"** düğmesini görürsünüz. Sonuç ham rapor metni olarak
değil, internet erişimi, DNS, bağlantı kalitesi ve plan bilgisi kartları olarak
gösterilir; IPv4/IPv6, MTU, bağdaştırıcı, VPN ve tam rapor "Teknik ayrıntılar"
altındadır. **"Desteklenmiyor", "kullanılmıyor", "ölçülemedi" ve "hata" ayrı
durumlardır** — örneğin çoğu mobil bağlantıda IPv6'nın bulunmaması bir arıza
değildir ve kırmızı gösterilmez.

**"Bu ağı kaydet"** düğmesi bulunduğunuz ağı listeye ekler; bunun için modu
kapatıp yeniden açmanız gerekmez. "Bu ağda kullan" ile "Kayıtlı ağlarda otomatik
kontrol" ayrı şeylerdir ve kartta açıklanır. Modu kapatmak kayıtlı ağları
silmez; bir ağı listeden çıkarmak ayrı bir işlemdir. Ağ değiştiğinizde önceki
ağın sonucu gösterilmez.

**Kayıtlı ağınız kendiliğinden tanınır.** Kart, kayıtlı bir ağdayken başlığında
**"Aktif · \<ağ adı\>"** yazar ve kontrol elle başlatılmayı beklemez:

- Ağ kimliği artık **motordan bağımsız** izlenir. Önceden hangi ağda olduğumuz
  yalnızca koruma çalışırken biliniyordu, bu yüzden koruma kapalıyken kart —
  kullanıcının az önce kaydettiği ağda bile — "kayıtlı değil" diyordu.
- Eşleşme yalnız ağ parmak izine bakmaz, **ağ adına da bakar**. Parmak izi erişim
  noktasının MAC adresini içerir ve telefon paylaşımı her açılışta yeni bir
  rastgele MAC dağıtır (Android ve iOS'ta varsayılan), yani dün kaydedilen ağ
  bugün tanınmayan bir anahtarla geliyordu. Ad eşleştiğinde kayıt bu oturumun
  kimliğiyle güncellenir; liste tek satır kalır.
- Uygulama açıldığında zaten kayıtlı bir ağdaysanız kontrol **bir kez
  kendiliğinden** çalışır (yalnızca "Kayıtlı ağlarda otomatik kontrol" açıkken).

**"Bağlantıyı kontrol et"** hiçbir şeyi değiştirmez: ölçüm için sıradan ICMP, DNS
ve bağlantı denetimi paketleri gönderir, kalıcı ağ ayarı veya trafik
sınıflandırma kuralı oluşturmaz. Değişiklik yapan tek şey yukarıdaki TTL
kuralıdır.

- IPv4 ve IPv6 adresi var mı, trafik geçiyor mu;
- ad çözümleme (DNS) çalışıyor mu;
- median / p95 RTT ve paket kaybı;
- parçalanmadan geçen en büyük IPv4 ICMP yükü (MTU sorunu, "sayfa yarım
  yükleniyor"un sık sebeplerinden biri);
- yerel bağdaştırıcı adresi 100.64/10 paylaşılan adres alanında mı (bu gözlem
  telefonun veya operatörün yukarısındaki CGNAT'ı tek başına kanıtlamaz);
- etkin olabilecek bir VPN/tünel bağdaştırıcısı var mı (en iyi çaba tespiti).

```powershell
DpiBypass.exe hotspot            # durum
DpiBypass.exe hotspot diagnose   # bağlantıyı incele
DpiBypass.exe hotspot cleanup    # eski alan adlarını güncel ayarlara taşı
DpiBypass.exe vodafone           # mod durumu: kural kurulu mu, kaç paket düzeltildi
DpiBypass.exe vodafone on        # bu ağı kaydet ve TTL kuralını kur
DpiBypass.exe vodafone off       # kuralı kaldır; kayıtlı ağları koru
DpiBypass.exe vodafone diagnose  # aynı tanılamayı Vodafone adıyla çalıştır
```

**Plan / hotspot hakkınız "Bilinmiyor" olarak raporlanır.** TTL, SSID, operatör
adı, APN ve IP aralığı operatörün kendi sebepleriyle ayarladığı şeylerdir;
hiçbiri bir aboneliğin neyi kapsadığını göstermez. Uygulama tahmin etmez.

### Eski ayar dosyaları

Bir ara sürüm (PR #11) TTL yeniden yazımını tamamen kaldırmış, kartın anahtarını
yalnızca salt-okunur tanılamaya bağlamıştı: Windows'ta mod "açık" görünürken
pakete hiç dokunulmuyordu, Linux sürümü ise aynı işi yapmaya devam ediyordu.
Mekanizma geri getirildi ve iki sürüm yeniden aynı davranışı gösteriyor.

Yükseltmede eski alan adları güncel olanlara taşınır: `HotspotTtlFix` →
`VodafoneModeEnabled`, `HotspotTtlValue` → `VodafoneTtl`, `HotspotDropIPv6` →
`VodafoneDropIPv6`, `HotspotTtlNetworks` → `VodafoneModeNetworks`. Kendi
seçtiğiniz TTL ve IPv6 tercihi korunur; kapsam, DNS, başlangıç ve diğer
tercihlere dokunulmaz. Geçiş idempotenttir. PR #11 tarafından daha önce işlenmiş
bir dosyanın Vodafone kimliği de bir kez geri yüklenir; kullanıcı daha sonra modu
kapatırsa tekrar açılmaz. `vodafone off` modu kapatır, `hotspot cleanup` ise
yalnız eski alan adlarını taşır.

Kullanılamayacak bir TTL (koruma eşiğinin altında ya da 255 üstünde) elle
yazılmışsa varsayılana döndürülür ve günlüğe yazılır; mod sessizce çalışmamaz.

## Lunar Client reklam engeli

Lunar Client başlatıcısının sağ alt köşesindeki reklam alanını **Overwolf**
doldurur; Moonsworth'ün kendi destek makalesi reklamları Overwolf'un sunduğunu
ve **GeoEdge**'in denetlediğini söyler. Başlatıcıda bunu kapatan bir seçenek
yoktur. Bu anahtar, reklamın geldiği adları makinenin çözmeyi reddetmesini
sağlar.

**Ayarlar** sayfasındaki *Lunar Client reklam engeli* anahtarı açıldığında
iki katman birden devreye girer:

| Katman | Nerede çalışır | Neyi kapsar |
| --- | --- | --- |
| **Hosts dosyası** | Windows çözümleyicisinin kendisi; uygulama kapalıyken de | Listedeki adlar birebir |
| **Yerel çözümleyici** | Koruma çalışırken, uygulamanın 127.0.0.1 DNS sunucusu | Listedeki adlar **ve altındaki bütün alt alan adları** |

İki katman ayrı ayrı raporlanır: kart, hangisinin yerinde olduğunu tek satırda
söyler. Koruma kapalıyken yalnız hosts katmanı çalışır, ki bu da başlatıcının
reklam yuvasını boş bırakmaya yeter.

Anahtar anında etki eder: ayar kaydedilir, hosts bloğu yazılır ve Windows'un DNS
önbelleği temizlenir, dolayısıyla **bundan sonraki her reklam isteği** engellenir.
Başlatıcı o sırada açıksa ekranda duran reklam, yuva bir sonraki kez
yenilendiğinde (birkaç saniye) kaybolur; başlatıcıyı yeniden açmak da aynı işi
yapar.

### Ping ve hıza etkisi: yok

Bu özellik **paket yoluna hiç dokunmaz**. Yaptığı tek şey, ad çözümleme
sırasında bir küme sorgusudur:

- Engellenen bir ad `0.0.0.0` / `::` olarak **yerelde** yanıtlanır. İstek ağa
  hiç çıkmaz, DoH turu yapılmaz, tek paket gönderilmez — dolayısıyla reklam
  isteği internetinizden pay almaz. Gerçek bir aramadan **daha hızlıdır**.
- Engellenmeyen bir adın ödediği bedel, sorgu başına **bir hash araması**dır.
- Yanıt `NXDOMAIN` değil olumlu bir yanıttır. Böylece istemci "bu ad yok" deyip
  başka bir çözümleyiciye sormaz; soru sorulduğu yerde biter, bağlantı da
  zaman aşımı beklemeden anında düşer.
- Adres dışındaki sorular (Chromium'un her bağlantıdan önce sorduğu HTTPS/SVCB
  kaydı gibi) hata değil **boş** yanıt alır; bu da yeniden denemeyi önler.

### Vodafone Sınırsız Modu ile birlikte

Sorunsuz çalışır ve o modun TTL kuralına dokunmaz. İkisi de bir aramayı
çözümlenmeden önce yakaladığı için sıra önemlidir: **önce reklam engeli
değerlendirilir**, dolayısıyla engellenen bir ad, altında IPv6 kısıtlaması olsa
da olmasa da aynı yanıtı alır; engellenmeyen bir ad ise Vodafone modunun IPv6
kuralına eskisi gibi tabidir. Bu davranış testlerle sabitlenmiştir.

### Listede ne var, ne yok

**Var:** Overwolf'un reklam ve telemetri sunucuları (`ads.overwolf.com`,
`tracking.overwolf.com`, `analyticsnew` / `analyticssec` / `newlog` /
`apps-errors` / `client-errors`), Overwolf'un pazarlama CDN'i
(`mrkt.forgecdn.net`), Moonsworth'ün analitik ucu
(`analytics.lunarclientprod.com`), GeoEdge, ve reklam yuvasının doldurulduğu
borsalar ile ölçüm firmaları (Google reklam sunucuları, PubMatic, OpenX,
Smartadserver, Criteo, Xandr, Moat, DoubleVerify ve benzerleri).

**Yok:** Lunar Client'ın giriş ve API sunucusu (`api.lunarclientprod.com`),
kozmetik ve varlık sunucuları, `www.lunarclient.com`, başlatıcı güncellemeleri,
CurseForge'un mod indirme uçları (`edge.forgecdn.net` gibi) ve elbette hiçbir
Minecraft sunucusu. Yani oyuna bağlanmanız, giriş yapmanız ve kozmetikleriniz
etkilenmez.

Anahtar kapatıldığında hosts dosyası **bulunduğu hâle birebir** geri döner:
yazılan blok iki işaret satırı arasında durur ve dışındaki hiçbir satıra —
girintisine, satır sonuna, sırasına — dokunulmaz. Uygulama kaldırıldığında da
aynı temizlik yapılır.

## Ping düşürme (Beta)

**DNS ve ayarlar → Ping düşürme** kartındaki anahtar, bilgisayarın tamamında
çalışan bir **akıllı kuyruk** açar. Oyun, görüşme, tarayıcı: internete çıkan her
şey bundan yararlanır; seçilecek bir hedef ya da başlatılacak bir test yoktur.

### Akıllı kuyruk

**Neyi düzeltir.** Bir indirme, yükleme, oyun güncellemesi ya da bulut
eşitlemesi hattı doldurduğunda modem bekleyen her şeyi tek sıraya dizer. Oyun
paketiniz o sıranın sonuna girer ve genelde 100-300 ms bekler. "Lag" diye
hissedilen şey çoğunlukla budur.

**Nasıl düzeltir.** Büyük aktarımların paketleri, hattın hızının hemen altında
bir hızla geçirilir. Böylece sıra modemde değil bilgisayarda oluşur; orada her
bağlantının kendi sırası vardır, seyrek konuşan (oyun, ses) öne geçer ve uzun
süre bekleyen aktarıma "yavaşla" denir (adil kuyruk + CoDel, RFC 8290).

- **Küçük paketlere hiç dokunulmaz.** Oyun, ses, DNS ve ping paketleri ile
  indirme onayları çekirdekten çıkmaz. Yerel ağ ve başka sürücülerin (oyun
  hızlandırıcı) paketleri de alınmaz.
- **Hat boşken hiçbir şey yapmaz.** Saniyede bir sayaç okunur, dakikada bir ping
  ölçülür. Kuyruk yalnız aktarım sürerken **ve** ping gerçekten yükselmişse
  açılır, hat sakinleşince kapanır.
- **Hattınızın hızını sormaz.** Saniyede beş ping ölçer; yükselirse aktarımı
  yavaşlatır, düşük kalırsa hızlandırır. Mobil hat gibi hızı değişen bağlantıları
  bu yüzden izleyebilir.
- **Sınırın doğru olduğunu denetler.** Telefon internetinde ping kendiliğinden de
  oynar. Hız kaybettiren bir sınır birkaç saniyede bir kısa süre kaldırılıp denenir;
  hat daha hızlı çıkarsa sınır açılır, bu dört kez olursa hat bırakılır.
- **Yaramıyorsa bırakır.** Hattı evdeki başka bir cihaz dolduruyorsa bu
  bilgisayarı yavaşlatmak işe yaramaz. Bu anlaşıldığında kuyruk kapanır ve kart
  nedeni söyler.
- **Bozulursa yoldan çekilir.** Kuyruk ya da uygulama kapanırsa sürücü tutamacı
  kapanır ve trafik Windows'un kendi yolundan sürer.

**Karttaki rakamlar.** "Önce" ve "Sonra", ikisi de **hattınız doluyken**
ölçülmüş ping'dir: ilki kuyruk devreye girmeden hemen önce, ikincisi devredeyken.
Hat henüz hiç dolmadıysa ikisi de boştur.

**Yapamadığı.** Hat boşken ping'inizi sunucunun uzaklığı ve operatörün yolu
belirler; bunu hiçbir program düşüremez ve kart bunu yazar. Aktarımlar tam hızın
biraz altında kalır. Yalnız bu bilgisayarın trafiği yönetilir.

**Ölçülen.** Gerçek Windows ve gerçek aktarımlarla, 20/5 Mbit/s'lik bir modem
taklidinin arkasında, sekiz koşuda: yükleme sürerken ping 368-399 ms'den 2-24 ms'ye,
indirme sürerken 47-70 ms'den 2-17 ms'ye indi; her seferinde hattın sakin hâlinin en
fazla 3 ms üstüne. Yükleme hızının %94-98'i, indirme hızının %89-95'i korundu.
Aktarımın ilk bir iki saniyesinde ping yine yükselebilir. Gerçek bir operatör
hattında henüz ölçülmedi. Ayrıntı: [LATENCY-RESEARCH.md, 4.5](LATENCY-RESEARCH.md).

### Ağ kartı ayarları ve elle yapılan testler

Bunların yanında, kartın **Ayrıntılar** bölümünde iki araç daha vardır:

1. **Boştaki gecikme:** aktif fiziksel bağdaştırıcının desteklediği güvenli NIC
   ayarlarını, seçtiğiniz hedefe karşı **dönüşümlü A/B ölçümüyle** tek tek sınar.
   Kazanç çıkarsa genelde 1-2 ms'dir.
2. **Yük altındaki gecikme:** siz bir indirme veya gönderim başlattığınızda RTT'ye
   ne olduğunu ölçer, ve isterseniz giden toplu trafiği Windows QoS ile
   sınırlayıp bunun gerçekten işe yarayıp yaramadığını ölçer. Test ham hattı
   görsün diye akıllı kuyruk test boyunca durur.

### Kartı kullanmak

Bu araçlar tek bir ana düğmeyle çalışır ve düğmenin adı sonuca göre değişir:
**"Bağlantımı analiz et"** ile başlarsınız, sonra sırayla **"Uygun ayarları
dene"**, **"Yük altında test et"**, **"Yeniden ölç"** veya **"Ayarları geri al"**
önerilir. Altında dört kısa kart durur — boştaki ping, yük altındaki ping, ping
dalgalanması ve paket kaybı — ve **ölçülmemiş bir alan boş kalır, sıfır
yazılmaz.** Bunları tek bir durum cümlesi ve tek bir öneri izler.

Çalışan her ölçüm — modu açmak, hızlı ölçüm, yük altında test — **"İptal et"**
ile durdurulabilir; durdurulan çalışma makineyi bulduğu hâle geri getirir.
Geçersiz bir hedef yazdığınızda hata alanın hemen altında görünür ve ölçüm
düğmeleri kapanır, böylece ekranda yeni hedef dururken eski hedefe ölçüm
yapılmaz.

Hangi yolun denendiği ve hangisinin denenmediği kartta ayrı ayrı yazılır:
"Bağlantı ölçümü", "Ağ kartı ayarları", "Yük altında ölçüm" ve "Gönderim
sınırı". Örneğin makinede değiştirilebilecek bir NIC ayarı yoksa bu tek satır
"uygun değil" der; ölçüm ve yük testi kullanılabilir kalır. Teknik seçenekler,
profil yönetimi, uç nokta seçimi, Traffic Guard ayarları ve tam rapor **"Ölçüm
ayrıntıları ve gelişmiş seçenekler"** başlığı altındadır.

Hangi ayarların neden denendiği, hangilerinin bilerek dışarıda bırakıldığı ve her
biri hangi resmî belgeye dayandığı **[LATENCY-RESEARCH.md](LATENCY-RESEARCH.md)**
dosyasında kaynak bağlantılarıyla yazılıdır.

### Neyi ölçtüğünüzü siz seçersiniz

| Hedef | Ne ölçülür | Ne ölçülmez |
| --- | --- | --- |
| **Genel internet referansı** | 1.1.1.1 / 8.8.8.8 / 9.9.9.9 ICMP RTT'si | Oyun sunucunuzun rotası. Bu hedef genel bağlantı sağlığıdır, **oyun sunucusu değildir** |
| **Çalışan oyun / uygulama** | Programın **TCP ve UDP** uç noktaları. UDP oturumları WinDivert'in FLOW katmanından (yalnız gözlem) bulunur; birden fazla aday varsa hangisini ölçeceğinizi siz seçersiniz. VALORANT seçildiğinde oyun içindeki sayısal **Network RTT** alanı ekrandan okunur | Gözlem başlamadan **önce** kurulmuş UDP bağlantıları — WinDivert bu olayları göremez, bu yüzden oyuna yeniden bağlanmanız istenir |
| **Özel sunucu** | `host`, `host:port`, `tcp://host:port`; port 25565 ise Minecraft Java durum sorgusunun **gerçek Ping/Pong süresi** | `udp://host:port` verilirse aynı adrese **rota referansı** ölçülür ve arayüz bunu böyle etiketler |

Bir uç nokta için ölçülen sayının ne olduğu her zaman yazılıdır:

| Araç | Ne ölçer |
| --- | --- |
| ICMP | Aynı adrese giden **rotanın** gidiş-dönüş süresi |
| `TCP/443 (el sıkışma süresi)` | Bağlantı kurma süresi — oturum içi RTT **değildir** |
| `TCP/… (EStats)` | Uygulamanın **zaten açık** olan bağlantısının, yığının kendi ölçtüğü RTT'si. Hiç paket gönderilmez |
| `Minecraft/25565` | Sunucunun kendi yanıt süresi (Server List Ping) |
| `VALORANT Network RTT (ekran)` | Oyunun kendi Network RTT sayacı. Pencereli Tam Ekran modunda kullanıcı yalnız sayı alanını bir kez seçer; ölçüm oyunu öne alır, saniyede bir OCR örneği alınır, görüntüler bellekte işlenip hemen silinir |

Hedef deney başında bir kez çözülür ve **sabitlenir**. A ve B kolları aynı IP,
aynı protokol ve aynı portu kullanır — RFC 2681'in Type-P kuralı budur; farklı
uçları ölçen iki sayı birbirinden çıkarılamaz.

Çok bağlantılı makinelerde değiştirilecek kart, geçmişte en çok bayt taşıyan
karttan seçilmez. Açık TCP bağlantısının yerel adresi veya Windows'un hedef IP
için seçtiği rota kullanılır; Ethernet, Wi-Fi, mobil veri ve telefon hotspot'u
aynı anda açık olsa da deney oyun trafiğini taşıyan arayüzde yapılır.

### Ölçüm

Her ölçüm aynı uca **peş peşe ve sabit aralıkla** probe gönderir (batch hâlinde
değil: eşzamanlı gönderim ağ kadar makinenin kendi gönderim kuyruğunu da ölçer).
İlk birkaç probe **ısınma** sayılır ve sonuçtan çıkarılır. Hesaplananlar:
minimum, **median, p95, p99**, jitter (ardışık farkların ortalaması), paket
kaybı, gateway median/p95 ve pencere boyunca bağdaştırıcının taşıdığı trafik.
ICMP engelliyse ölçüm açıkça `TCP/443` olarak etiketlenen bağlantı süresiyle
sürer.

**p99, iki kolda da en az 100 geçerli yanıt olmadan karar metriği olamaz.** 40
örnekten hesaplanan bir "p99" en kötü örnektir, yüzdelik değil; arayüz ve JSON
çıktısı bu durumda p99 yerine "örnek yetersiz" der.

### Dönüşümlü A/B (ABBA)

Tek bir önce/sonra çifti, 2 ms'lik bir iyileşmeyi 2 ms'lik bir dalgalanmadan
ayıramaz. Dahası, her turu hep A→B sırasında ölçmek, koşu boyunca kayan her
şeyi (makinenin ısınması, hattın sakinleşmesi) tek bir kola yükler. Bu yüzden
sıra her turda değişir:

```
tur 1:  A ölç (ayarsız) → uygula → bekle → B ölç → geri al → bekle
tur 2:  uygula → bekle → B ölç → geri al → bekle → A ölç
tur 3:  A ölç → uygula → …
```

Her yazmadan sonra o ayarın kendi **oturma süresi** kadar beklenir; sürücü
değişikliğinden hemen sonraki paketler durumu değil geçişi ölçer.

Bir tur şu durumlarda **atılır ve tekrarlanır**: iki yarı farklı yük altındaysa,
CPU yükü belirgin değiştiyse, güç kaynağı AC↔batarya değiştiyse, Wi-Fi sinyali
veya bağlantı hızı belirgin değiştiyse. Rota, bağdaştırıcı veya erişim noktası
(BSSID) değişirse **tur tamamen iptal edilir** — artık aynı yol ölçülmüyordur.

Sonuç kararsızsa örnek sayısı büyütülür (40 → 120). Hâlâ kararsızsa, ya da süre
sınırına gelinirse, cevap "hayır"dır.

### Kabul kuralı

Bir ayar ancak şunların **hepsi** doğruysa kalır:

- aynı metrikteki kazanç turların çoğunda tekrarlanır;
- hiçbir turda aynı büyüklükte ters sonuç yoktur;
- kazanç, turların birbiriyle olan uyuşmazlığından (robust yayılım) büyüktür;
- yeniden örneklenen (bootstrap) eşli fark aralığının alt sınırı **sıfırı
  dışlar**;
- turların hepsi aynı sırada ölçülmemiştir.

Şunlardan herhangi biri adayı anında bitirir: uzak ucun yanıt vermemesi, paket
kaybının bir probe'dan fazla artması, median / p95 / p99 / jitter'da anlamlı
gerileme, sürücünün değeri canlı uygulamaması, geri alınamayan bir yazma. CPU
maliyeti olan bir ayar (RSC, LSO) **iki kat** büyük bir
kazanç göstermek zorundadır.

VALORANT'ın bir piksel hassasiyetindeki sayacı için kabul eşiği en az **2 ms
veya başlangıç RTT'sinin %5'i**, güven düzeyi %95 ve geçerli kare oranı en az
%80'dir. Oyun içi sayaç paket adedi vermediği için bu kaynaktan paket kaybı
üretilmez; arayüzde “ölçülmedi” yazılır. Son paket doğrulaması dört eşli tur ve
60'ar geçerli RTT örneği kullanır.

**Tam paket doğrulaması:** adaylar tek tek kabul edildikten sonra tek bir son
ölçüm alınmaz. Kabul edilen ayarların **tamamı**, yine dönüşümlü sırayla,
özgün duruma karşı yeniden ölçülür. Yalnız bu eşli doğrulama da kazanç
gösteriyorsa değişiklikler kalıcı olur; aksi hâlde hepsi geri alınır.

### Yük altındaki gecikme

Ev bağlantılarında en büyük ms kazancı genelde boştaki ping'den değil,
**bir şey gönderirken oluşan kuyruklanmadan** gelir. "Yük altında test et"
şunu yapar:

1. boştaki RTT'yi ölçer;
2. **siz** bir gönderim başlatana kadar bekler ve bağdaştırıcı sayaçlarından
   hattın gerçekten dolduğunu doğrular;
3. o pencerede aynı uca RTT'yi tekrar ölçer;
4. aynısını indirme yönü için yapar;
5. gönderim ve indirme kuyruklanmasını **ayrı ayrı** raporlar.

**Uygulama hiçbir veri göndermez veya indirmez.** Yük sizin başlattığınız
trafiktir; gelmezse cevap "ölçülmedi" olur, tahmin değil. Aynı şekilde, boştaki
ölçüm için hattın gerçekten boşalması gerekir: bir aktarım sürerken test
başlatırsanız çalışma "ölçüm tamamlanmadı" der ve aktarımları durdurup yeniden
denemenizi ister. Bu bir "kazanç yok" sonucu değildir.

"Yüklü" tek bir durum değildir. Kapasite, aktarımınız hızlanıp **plato yaptığında**
öğrenilir (tek bir pencereden değil), yön başına ayrı saklanır, ve üç ayrı durum
raporlanır: *trafik var*, *kapasiteye yaklaştı* (%60) ve *hat doydu* (%85).
Kuyruklanma iddiası **yalnız doygunlukta** üretilir. Kapasite yeterince
ölçülemediyse cevap "ölçülemedi"dir — "bufferbloat yok" değildir.

Derin test bir sihirbazdır ve her aşamada ne beklendiğini söyler: hedef
doğrulama → hattın boşalması → boştaki değer → *gönderimi başlatın* → ölçüm →
*gönderimi durdurun* → ilke uygulama → *yeni bir gönderim başlatın* → ölçüm →
indirme aşaması → doğrulama turu. Anlık hız, kapasiteye yaklaşma yüzdesi, kalan
süre, kullanılan veri ve bir **iptal** düğmesi her aşamada görünür.

### Traffic Guard (isteğe bağlı, varsayılan kapalı)

Gönderim kuyruklanması bulunursa ve siz açıkça açtıysanız, seçtiğiniz **tek bir**
uygulamanın giden trafiği Windows'un kendi Policy-based QoS mekanizmasıyla
sınırlanır, sonra yük altındaki gecikme yeniden ölçülür.

Sınır sabit bir yüzde **değildir**: birkaç aday sınır uygulanıp ölçülür ve
sıralama yük altındaki p95 → p99 → kuyruklanma farkı → jitter → kayıp → korunan
throughput önceliğiyle yapılır. İki mod vardır — *Dengeli* (hızı olabildiğince
korur) ve *En düşük gecikme* (daha fazla hız kaybını kabul eder ve kaybı size
gösterir). Kazanan sınır, **aramada kullanılmayan ayrı bir doğrulama turunda**
yeniden sınanır.

Windows bir QoS ilkesini yalnız **ilke oluşturulduktan sonra açılan** bağlantılara
uygular. Bu yüzden test sırasında aktarımı durdurup yeniden başlatmanız istenir,
ve yeni bir bağlantı görülmeden hiçbir sonuç üretilmez. Sınırlanan, **oyununuz
değil** adını verdiğiniz toplu aktarım uygulamasıdır; uygulama çalışan süreçler
arasından doğrulanır.

Başlangıç gönderimi hattın gerçekten doyduğunu kanıtlamak zorundadır. Hız sınırı
uygulandıktan sonraki turda aynı şart aranmaz: çalışan bir sınırın amacı zaten
aktarımı doygunluğun altına indirip kuyruğu boşaltmaktır. Aday tur yine etkin
gönderim, ölçülen hız sınırına uyum, korunan throughput ve ayrı doğrulama turuyla
kanıtlanır.

- İlke yalnız **`DPIBypass.Latency.`** ön ekiyle oluşturulur; başka hiçbir ad
  oluşturulmaz, değiştirilmez veya silinmez.
- Sizin veya yöneticinizin (GPO) mevcut QoS ilkelerine **dokunulmaz**. Rakip bir
  hız sınırlama ilkesi varsa otomatik müdahale atlanır ve size söylenir.
- İlke `ActiveStore`'da tutulur: yeniden başlatmadan sonra kalmaz.
- Kuyruklanma **ölçülerek** azalmazsa, paket kaybı artarsa veya gönderim hızı
  fazla düşerse ilke silinir.
- İlke oluşturulduktan sonra depodan **her koşul ve eylem** tek tek geri okunur:
  ad, depo, uygulama eşleşmesi, protokol, hedef öneki ve portu, hız sınırı, DSCP
  ve öncelik. Biri tutmuyorsa ilke oluşturulmuş sayılmaz.
- Ölçülen bayt hızı sınırla tutarlı değilse o tur, o sınır hakkında veri
  sayılmaz — ilke depoda görünüyor olsa bile.
- DSCP işaretlemesi tek başına kazanç sayılmaz: router'ın onu sınıflandırıp
  sınıflandırmadığı bu uçtan görülemez.

### Nerede olduğunu söyler

Gecikmenin ne kadarının ilk atlamada, ne kadarının operatör ve internet yolunda,
ne kadarının kendi trafiğinizin ürettiği kuyrukta olduğu ayrıştırılır. İlk atlama
1 ms ve uzak uç 70 ms ise hiçbir bağdaştırıcı ayarı bunu değiştirmez — ve bunu
söylemek sekiz ayarı deneyip bir şey bulamamaktan daha faydalıdır.

**Bunlar aynı şey değildir ve arayüz hiçbirini diğerinin yerine göstermez:**

| Kavram | Nedir | Neyle düşer |
| --- | --- | --- |
| Boştaki ping | Hat boşken gidiş-dönüş süresi | Mesafe ve rota; yerelde çok az şey |
| Yük altındaki gecikme | Siz gönderirken/indirirken RTT | Akıllı kuyruk (iki yön) |
| Jitter | Ardışık paketler arası fark | Kararlı hat, kablolu bağlantı |
| Paket kaybı | Yanıtsız probe oranı | Hat/kablo/radyo kalitesi |
| DNS çözümleme süresi | Ad çözme gecikmesi | DNS sağlayıcısı — **RTT değildir** |
| ISP/WAN rota gecikmesi | Operatör ve internet yolu | Bu yazılımla **düşürülemez** |

### Dokunulan ve dokunulmayan

Sürücü gerçekten destekliyorsa denenenler (hepsi standart NDIS registry
keyword'üyle eşleşir, yerelleştirilmiş görünen ad **hiç okunmaz**):

- `*RscIPv4` / `*RscIPv6` → 0 (yalnız TCP hedefinde, yalnız RSC gerçekten
  çalışıyorsa)
- Wi-Fi'da Native WLAN **media streaming mode** → açık (yalnız prizde ve
  mevcut değer kapalıysa)
- etkin güç planının Wi-Fi **AC güç tasarrufu** → maksimum performans (yalnız
  prizde ve mevcut değer farklıysa)
- `*LsoV2IPv4` / `*LsoV2IPv6` → 0 — **şu anda hiçbir tur tarafından denenmiyor.** LSO
  yalnız toplu gönderimi etkiler ve boştaki gecikme turunda parçalanacak büyük bir
  blok yoktur; yük altındaki lane ise NIC ayarı değil hat ve QoS ölçer. Katalogda
  kalma nedeni, eski bir kayıttan geri yükleyebilmektir.

Wi-Fi streaming isteğinin Windows oturumu ölçüm boyunca ve ayar kabul edilirse
mod açık kaldığı sürece korunur. Oturumu ayarı yazdıktan hemen sonra kapatmak,
Windows'un isteği geri almasına ve özgün ayarların iki kez ölçülmesine yol
açıyordu. Geri alırken yalnız uygulamanın kendi oturumu bırakılır.

İşlemci maliyeti yüksek olmayan ayarlarda **tekrarlanan 1 ms median kazanç**,
başlangıç pinginin yüzdesi küçük kaldığı için elenmez. Önceki yüzde eşiğinin
altında kalan bu kazançlar dört eşli turla ve ardından ayrı paket doğrulamasıyla
kontrol edilir; saat çözünürlüğü, gürültü, paket kaybı ve kötüleşme kontrolleri
korunur. Eski yöntemle kaydedilmiş sonuçlar ilk çalıştırmada yeniden ölçülür.
Bu, her bağlantıda ping düşüşü garantisi değildir; sürücü, Wi-Fi ve operatör
koşulları sonucu belirler.

**Bir ayar "uygulandı" sayılmaz, kanıtlanır.** Microsoft'un kendi belgesi
`-NoRestart` için *"Many advanced properties require restarting the network
adapter before the new settings take effect"* diyor — yani registry'nin yeni
değeri göstermesi sürücünün onunla çalıştığını kanıtlamaz. Değer önce yeniden
başlatmadan yazılır; `Get-NetAdapterRsc` / `Get-NetAdapterRss` /
`Get-NetAdapterLso` ayarın **gerçekten etkin** olduğunu bildirirse ölçüm başlar.
Bildirmiyorsa değer hemen geri alınır ve ayar **ölçülmez**.

**Ağ kartı hiçbir zaman yeniden başlatılmaz.** `*InterruptModeration`, `*EEE` ve
`*RSS` ancak kart yeniden başlayınca etkinleştiği için denenmez: yeniden başlatma
bütün bağlantıları keser, telefon hotspot'u geri gelmeyebilir ve Vodafone Sınırsız
Modu'nun kartta tuttuğu TTL değeri silinir.

**İnternet giderse ayar kendiliğinden geri alınır.** Kalan ayarlardan sonra bağlantı
beş dakika boyunca dört kez denetlenir. Yanıt gelmezse özgün değerler geri yüklenir;
bağlantı bununla geri geliyorsa o ayar 3 gün boyunca yeniden denenmez.

`SelectiveSuspend`, `D0PacketCoalescing` ve `DeviceSleepOnDisconnect` **artık
aday değildir**. İlki yalnız uzun boşluktan sonraki ilk paketi etkiler ve sürekli
probe gönderen bir deney o durumu hiç üretmez; ikincisi yayın/çoklu yayın
alımlarını birleştirir ve unicast oyun trafiğine mekanizması yoktur; üçüncüsü
bağlantı kesildiğinde ne olduğunu yönetir. Üçü de yalnız eski bir kayıt taşıyan
makineler için **geri yüklenebilir** listede kalır.

**Checksum offload hiçbir koşulda kapatılmaz.** Microsoft bunların her iş
yükünde açık kalmasını önerir ve RSS, RSC, LSO bunlara bağımlıdır.

MTU, TCP autotuning, ECN, Nagle/registry hack'leri, `NetworkThrottlingIndex`,
`SystemResponsiveness`, HPET/timer ayarları, DNS, IPv6, route/metric, firewall,
güvenlik servisleri, güç planının kendisi ve işlem önceliği değiştirilmez. Wi-Fi
için yalnız etkin planın prizdeki kablosuz alt ayarı A/B deneyine alınabilir.
Bağdaştırıcı hiçbir zaman yeniden başlatılmaz. VPN, TAP/TUN, Hyper-V, Docker ve WSL
sanal bağdaştırıcıları atlanır. Paket yoluna hiç dokunulmaz: bu özellik tek bir
WinDivert tanıtıcısı açmaz, oyun ve ses trafiği normal Windows ağ yolunda kalır.

Bu özellik ISP rotasını değiştirmez, VPN değildir ve uzaktaki oyun sunucusunu
fiziksel olarak yakınlaştırmaz.

### "Kazanç bulunamadı" kapalı demek değildir

Mod açıkken yerel olarak düzeltilebilir bir şey bulunamazsa arayüz **kapalı
göstermez.** Ayırt edilen durumlar:

| Durum | Ne demek |
| --- | --- |
| `Kapalı` | Anahtar kapalı |
| `Açık · ölçülüyor` | Başlangıç ölçümü sürüyor |
| `Açık · hızlı test yapılıyor` | Ayar değiştirmeden ölçüm |
| `Açık · yük altında derin test yapılıyor` | Sizin trafiğiniz bekleniyor/ölçülüyor |
| `Açık · NIC ayarı medianı X ms, p95'i Y ms azalttı` | Doğrulanmış kazanç uygulandı |
| `Açık · Traffic Guard gönderim kuyruklanmasını X ms azalttı` | Ölçülmüş QoS kazancı |
| `Açık · ağ izleniyor · yerel olarak uygulanabilir kazanç bulunamadı` | Mod çalışıyor, yapılacak bir şey yok |
| `Açık · gecikmenin X ms'i ISP/WAN rotasında; yerel ayar bunu değiştiremez` | Fiziksel sınır |
| `Derin test gerekli · yalnız boşta bağlantı ölçüldü` | Yük altındaki tablo bilinmiyor |
| `Açık · müdahale geri alındı · <neden>` | Bir aday denendi ve geri alındı |
| `Desteklenen NIC adayı yok · hedef ve yük tanılaması kullanılabilir` | Sürücü hiçbir güvenli ayar sunmuyor |
| `Geri yükleme bekliyor` / `Başarısız` | Kurtarma gerekiyor; yeni ölçüm başlatılmaz |

### Profil ve kurtarma

Doğrulanan sonuç **ağ + bağdaştırıcı + sürücü yetenek parmak izi + ölçüm hedefi
+ ölçüm yöntemi sürümü** anahtarıyla `latency-profiles.json` içinde saklanır.
Aynı ağa dönüldüğünde tam ölçüm yerine kayıtlı ayarlar yeniden uygulanır ve
taze bir doğrulama ölçümüyle onaylanır; onaylanmazsa geri alınır ve profil
silinir.

**Elemeler ile kabuller aynı güven seviyesinde tutulmaz.** Bir kabul her
tekrarında yeniden kanıtlanır; bir eleme ise yalnız sessizce bir adayı ölçüm
dışı bırakır. Bu yüzden elemeler **3 gün** sonra, kabuller **30 gün** sonra
geçersizdir — ve bir eleme yalnız ölçüldüğü koşullar hâlâ geçerliyken sayılır:
hedef, güç kaynağı, erişim noktası, sinyal seviyesi veya "yük altında ölçüldü mü"
değişirse aday yeniden ölçülür.
Ayrıntılar bölümündeki **"Zorla yeniden ölç"** düğmesi ve `latency retest`
komutu önbelleği tamamen atlar.

**Yalnız gerçekten ölçülmüş bir sonuç eleme sayılır.** Hiç denenemeyen bir
aday — kartın yeniden başlatmadan uygulamadığı, sürücünün desteklemediği,
süre sınırına takılan, siz durdurduğunuz veya ağ değiştiği için yarım kalan —
"faydasız" olarak kaydedilmez ve sonraki çalışmada atlanmaz. Bu ayrımı yapmayan sürümlerin bıraktığı kayıtlar
ölçüm yöntemi sürümüyle geçersiz sayılır; bu tek bir yeniden ölçüme mal olur.

Dosyada adres, SSID, BSSID veya tam işlem yolu tutulmaz; ağ, erişim noktası ve
hedef kısa hash'lerle temsil edilir ve hiçbir yere gönderilmez.

Özgün değerler `C:\ProgramData\DPI Bypass\latency-snapshot.json` içinde,
her adımdan **önce** yazılan bir durum damgasıyla tutulur
(`SnapshotCreated → CandidateApplied → Verifying → Committed`). Dosya artık
yalnız NIC özelliklerini değil, bu uygulamanın oluşturduğu QoS ilkelerini de
taşır. Mod kapatıldığında, ağ değiştiğinde, uygulama normal kapandığında ve
kaldırma başlamadan önce geri yüklenir. Yarım kalmış bir çalışma — crash,
elektrik kesintisi, süreç sonlandırma — sonraki açılışta **modun açık olup
olmadığına bakılmaksızın** geri alınır. Geri alınamayan bir kaynak, geri
alınabilenleri engellemez; çözülemeyen kayıtta korunur ve yeni bir optimizasyon
başlatılmaz.

## Ping ve hıza etkisi

Tasarım gereği yok denecek kadar az:

- Çekirdek süzgeci yalnızca **giden, 80/443 hedefli, veri taşıyan TCP
  paketlerini** alır. ICMP (ping), UDP, Discord ses trafiği ve indirme akışı bu
  sürece hiç girmez.
- Girenler arasında da yalnızca bağlantının **ilk mesajı** (ClientHello / HTTP
  istek başlığı) değiştirilir; sonraki hiçbir bayta dokunulmaz.
- ClientHello'nun ikinci paketi yakalanabilsin diye 443'e giden, TLS kaydı
  başlatmayan kısa paketler de süzgece girer. Bunların geri kalanı yüklemelerin
  son parçalarıdır ve değiştirilmeden geçirilir. Tam boy yükleme paketleri girmez.
- Bağlantı başına kalıcı durum tutulmaz; yalnızca ikinci yarısı beklenen el
  sıkışmalar (en çok 256) ve son saniyelerde işlenen bağlantılar hatırlanır.
- Ping düşürme açıksa, hattınız dolduğunda büyük aktarım paketleri akıllı
  kuyruktan geçer ve aktarım biraz yavaşlar. Hat boşken bunun etkisi yoktur.
- **Windows'un indirme sınırını bulur.** Bazı "internet hızlandırma" programları
  Windows'un alma penceresini büyütmesini kapatır; o zaman tek bir indirme 64 KB'lık
  pencerede kalır ve 50 ms uzaktaki bir sunucudan 10 Mbit/s'yi geçemez. Uygulama böyle
  bir bilgisayarda ilk sayfada haber verir. "Düzelt" derseniz Windows'un kendi ayarına
  (`autotuninglevel=normal`) döndürür. Sormadan değiştirmez.
- **Ölçülen.** GitHub'ın Windows makinelerinde, Discord'un sunucusundan dört bağlantıyla:
  1 Gbit/s'lik indirme koruma açıkken de kapalıyken de 1000 Mbit/s; işlemci kullanımı
  bir makinede %10'dan %12'ye, ötekinde %16'dan %21'e çıktı. Çok daha hızlı hatlarda
  korumanın bedeli var: altı koşuda, 5-13 Gbit/s'lik indirme %16-56 yavaşladı. Hiçbir
  pakete uymayan bir süzgeç de aynı bedeli getiriyor; yani bu, WinDivert sürücüsünün açık
  olmasından gelir. Alma penceresi kapatıldığında tek indirme altı koşuda 2,0-4,3
  Gbit/s'den 50-350 Mbit/s'ye düştü, "Düzelt" ile 2,5-5,4 Gbit/s'ye döndü. Ev hatlarında
  ölçülmedi.
- Trafik bir vekil sunucudan (proxy) veya VPN'den geçmez; paketler doğrudan
  hedefe gider.
- Otomatik ayarlama, çalışan yöntemler arasından en düşük gecikmeliyi seçer;
  bölme yöntemleri hiçbir paket düşürmediği için sıfır ek gecikme getirir.

## Arka planda RAM ve CPU

Uygulama tepsideyken ya da simge durumundayken korumayı sürdürür, ama
görüntülemeye ait hiçbir iş yapmaz:

- Sayaç zamanlayıcısı **durur**; yavaşlamaz. Pencere geri geldiğinde her şey
  anında yeniden okunur.
- Simge durumuna küçültmek de "görünmüyor" sayılır ve tepside açılan bir oturum
  baştan bu durumda başlar.
- Günlük satırları ve korunan site listesi kendi sınırlı kuyruklarında bekler;
  pencere döndüğünde toplu olarak aktarılır. Günlük dosyasına yazma değişmez.
- Pencere beş saniye görünmez kaldıktan sonra çalışma kümesi işletim sistemine
  geri verilir ve ekran okuma (OCR) motoru her ölçümün sonunda serbest bırakılır.
- Düşük gecikme kipi açıkken ayrı bir ağ izleyicisi daha kurulmaz; uygulama tek
  bir izleyiciyi paylaşır.
- Koruma çalışırken 15 saniyede bir sağlık denetimi yapılır. Bu denetim yalnızca
  birkaç alan okur (süzgeç açık mı, dinleyiciler ayakta mı) — ağa çıkmaz, disk
  okumaz; bir şey durmuş olmadıkça hiçbir iş yapmaz.

Ayrıntı ve doğrulama adımları için `docs/background-footprint.md`.

## Ekran arayüzü

Windows 11'in Fluent görünümünü kullanır ve sistem açık/koyu temasını canlı
olarak izler. Arayüzdeki simgeler **Microsoft Fluent System Icons** ailesinden
alınmıştır; her simge çizildiği boyutta (16-20 DIP için 20 piksellik, 24 DIP ve
üzeri için 24 piksellik çizim) kullanılır, seçili sekmenin simgesi dolu
varyantına geçer. Logo 16 pikselden 1024 piksele kadar her boyutta ayrı ayrı
gömülüdür ve arayüzde yüksek çözünürlüklü kaynaktan çizilir; böylece tepside,
görev çubuğunda, kurulum sihirbazında ve %350 ölçeklemede bulanıklaşmaz.

Ana ekranın başında tek bir **bağlantı denetimi** vardır: solda bağlan/kes
düğmesi ve çevresinde durumun rengini taşıyan halka, sağda ne olduğunu ve ne
yapılacağını yazan başlık ile cümle. Gösterilen her aşama — *Koruma açılıyor → Çalışan yöntem aranıyor →
Siteler deneniyor → Koruma açık* — motorun gerçekten bildirdiği bir aşamadır;
sahte yüzde yoktur ve animasyon için hiçbir şey bekletilmez. Hemen altında
"Bir sorun mu var?" kartı en sık dört durumu sıralar; satırın her yeri çözümü açar. Kapalı
duran **Ayrıntılar** bölümündeki dört kutucuk ise kararı kolaylaştıran bilgileri taşır: **kullanılan yöntem**, **gecikme**
(hangi hedefe ve hangi yöntemle ölçüldüğü yazılı), **bağlantı kararlılığı**
(dalgalanma ve ölçülebiliyorsa paket kaybı) ve **güncel trafik** — bu son
değer o anda akan trafiktir, hattın azami hızı değildir. Ölçülmemiş her değer
"Ölçülmedi" yazar.

Sekmeler: **Durum** (açma düğmesi, sık karşılaşılan durumlar, ayrıntılar),
**Neler korunsun**, **Siteler**, **Yöntem**, **Ayarlar**,
**Günlük**.

### Görünüm: Mica / Acrylic cam / Düz

Varsayılan **Mica**'dır. "Ayarlar" sayfasındaki **Görünüm** kartından değiştirilir:

| Seçenek | Ne yapar |
| --- | --- |
| **Mica (önerilen)** | Pencere rengini masaüstü duvar kâğıdından alır; kartlar bu rengi hafifçe geçirir. Arkadaki pencereler görünmez. Desteklemeyen Windows'ta düz yüzey çizilir. |
| **Acrylic cam** | Gerçek saydamlık: arkadaki pencereler bulanık görünür. Daha çok kaynak kullanır. |
| **Düz** | Tek renk yüzey. Her makinede aynı görünür, en az kaynağı kullanır. |

Eski sürümden gelen "Düz" ayarı bir kez Mica'ya alınır; sonra seçtiğiniz kalır.

Yazı tipi uygulamayla gelir: [Inter](https://github.com/rsms/inter). Windows 10 ve
11'de aynı görünür, bilgisayara ayrıca kurulmaz. Inter'de olmayan harfler Windows'un
kendi yazı tipiyle çizilir.

Sistem arka planları Windows 11 22H2 (yapı 22621) ve sonrasını gerektirir.
Saydamlık efektleri kapalıyken veya pil tasarrufu açıkken Acrylic çizilmez ve
uygulama düz yüzeye değil **Mica'ya** düşer; yüksek karşıtlık teması, uzak
masaüstü oturumu, yazılımsal işleme veya masaüstü birleştirmenin kapalı olması
durumlarında düz yüzeye geçilir. Hangi durumun geçerli olduğu kartın altında
bir cümleyle, "Teknik ayrıntılar" başlığı altında da tüm girdileriyle birlikte
yazılıdır. Aynı kartta **uygulama içi hareketi azalt** anahtarı vardır;
Windows'un kendi animasyon tercihi kapalıysa bu ayardan bağımsız olarak zaten
uygulanır.

Uygulamadaki bütün kısa animasyonlar tek yerden yönetilir
(`src/DpiBypass.App/Infrastructure/Motion.cs`): halkanın çizilmesi, sayfa ve
kart geçişleri, anahtarlar, renk değişimleri. Bu anahtar hepsini birden kapatır.
Pencere küçültülmüşken ya da tepsideyken hiçbiri çalışmaz.

### Karşılama

Uygulamayı **elle** açtığınızda pencerenin içerik alanını kaplayan kısa bir
karşılama gösterilir. Bu deneyim pencerenin içindedir: pencere boyutu, konumu
ve sistem başlık çubuğu (kapat/küçült/büyüt) hiç değişmez. İlk açılışta dört
kartlık bir tanıtım (Geri / İleri / Atla) gösterilir; sonraki elle açılışlarda
tek satırlık bir karşılama görünür ve kendiliğinden uygulamaya geçer.
"Açılışta göster" tercihi kapatılabilir, tanıtım "DNS ve ayarlar" sayfasından
yeniden açılabilir. Windows ile sessiz başlangıçta ve tepsiden geri dönüşte
karşılama gösterilmez.

Pencereyi kapatmak korumayı durdurmaz; uygulama tepside çalışmaya devam eder.
Kısayolu yeniden çalıştırmak ya da tepsi simgesine tıklamak pencereyi geri
getirir.

> **Simgeyi göremiyor musunuz?** Windows 11, ilk kez gördüğü bildirim alanı
> simgelerini saatin yanındaki **^** okunun altına gizler. Oku açıp simgeyi
> görev çubuğuna sürüklerseniz kalıcı olarak orada durur. Simge olmasa da
> kısayolu yeniden çalıştırmak pencereyi her zaman öne getirir.

Uygulama, pencereyi ilk kez göstermeden tepside başlamaz: kurulumdan sonraki ilk
çalıştırma ve ilk oturum açma her zaman pencereyi açar. Sonraki açılışlarda
"Açılışta pencereyi göstermeden tepside başla" ayarı geçerlidir. Pencereyi her
koşulda açmak için `DpiBypass.exe --show` kullanılabilir.

## Komut satırı

```powershell
DpiBypass.exe --show              # pencereyi her koşulda aç
DpiBypass.exe status              # genel durum
DpiBypass.exe test [alanadı]      # erişimi sına (varsayılan: discord.com)
DpiBypass.exe search              # yöntemi yeniden ara
DpiBypass.exe domains             # korunan alan adları
DpiBypass.exe strategies          # yöntem kataloğu
DpiBypass.exe isps                # operatör profilleri
DpiBypass.exe enable / disable    # korumayı aç / kapat
DpiBypass.exe vodafone on / off   # Vodafone Sınırsız Modu'nu aç / kapat
DpiBypass.exe vodafone diagnose   # Vodafone bağlantısını incele
DpiBypass.exe hotspot diagnose    # mobil paylaşım bağlantısını incele
DpiBypass.exe hotspot cleanup     # eski alan adlarını güncel ayarlara taşı
DpiBypass.exe latency status                 # düşük-gecikme durumu
DpiBypass.exe latency status --json          # otomasyon için kararlı şema
DpiBypass.exe latency on / off               # ölçümlü optimizasyonu aç / kapat
DpiBypass.exe latency test --target mc.sunucu.com:25565
                                             # kalıcı ayar değiştirmeden ölç
DpiBypass.exe latency target mc.sunucu.com:25565
                                             # ölçüm hedefini kalıcı ayarla
DpiBypass.exe latency optimize --quick       # hızlı ölçüm
DpiBypass.exe latency optimize --deep        # yük altında derin test
DpiBypass.exe latency loaded-test            # yük altında derin test
DpiBypass.exe latency retest                 # kayıtlı sonucu yok say, baştan ölç
DpiBypass.exe latency report                 # son tam raporu yazdır
DpiBypass.exe latency profiles clear         # kayıtlı per-ağ sonuçlarını sil
DpiBypass.exe latency restore                # özgün NIC değerlerini kurtar
DpiBypass.exe restore-dns         # DNS ayarlarını geri yükle
DpiBypass.exe --health-check [sn] # çalışan kopyanın penceresini açmasını bekle
DpiBypass.exe --ui-selftest       # arayüzü sına ve çık (ağ motorunu açmaz)
```

`--health-check` tek örnek kilidini almaz: yalnızca çalışan kopyadan penceresini
açmasını ister ve pencere gerçekten göründüğünde `0`, çalışan kopya pencereyi
açamazsa `1`, çalışan bir kopya yoksa `2` döner. Henüz açılmakta olan bir kopya
durumunu bildirdiği için beklenir —
kurulum betiği de kurulumun başarılı sayılıp sayılmayacağına bununla karar verir.
"Gerçekten göründü" burada tam anlamıyla ilk karenin çizilmiş olmasıdır: yalnızca
pencere tanıtıcısı oluşmuş, hiç çizilmemiş bir pencere `0` döndürmez.

`--ui-selftest` uygulamayı normal biçimde açar, penceresinin gerçekten çizilip
çizilmediğini ölçer ve sonucu çıkış koduyla bildirip kapanır. Paket sürücüsünü
açmaz, DNS'e dokunmaz ve denetim kanalını başlatmaz; bir arıza bulursa pencere
durumunu ve açılış izlemesini `%LocalAppData%\DPI Bypass\logs\ui-diagnostics.log`
dosyasına yazar. Self-test ayrı bir örnekte çalışır; kurulu çalışan kopyaya katılmaz.

Durum ve denetim komutları, adlandırılmış bir kanal üzerinden **çalışan
uygulamaya** bağlanır — ayarları dosyadan okuyup tahmin etmez. Uygulama
kapalıysa komut bunu söyler. Çıktının konsola yazılabilmesi için komutu
**yönetici olarak açılmış** bir PowerShell/cmd penceresinden çalıştırın;
yükseltilmemiş bir konsoldan çalıştırıldığında sonuç bir iletişim kutusunda
gösterilir.

## Gereksinimler

- Windows 10 sürüm 1809 veya daha yenisi / Windows 11, 64 bit
- Ağ işlemleri için yönetici onayı (GUI normal kullanıcı olarak açılır; sürücü/DNS işlemleri ayrı helper'da çalışır)
- .NET kurmanız gerekmez; uygulama çalışma zamanını kendi içinde taşır

## Otomatik başlatma

Kurulumda uygulama Windows'un **Başlangıç Uygulamaları** listesine eklenir. Bu
kayıt, **normal kullanıcı** olarak çalışan `DpiBypass-Autostart` görevini tetikler.
Ağ işlemleri için yönetici onayı **bir kez** istenir: kurulumda ya da korumayı ilk
açtığınızda. O onayla yalnızca bu kullanıcının başlatabildiği, tetikleyicisi olmayan
bir motor görevi kaydedilir ve sonraki açılışlarda onun üzerinden devam edilir. Bu,
Program Files altına kurulmuş uygulama için geçerlidir; başka bir klasörden
çalıştırılan taşınabilir kopya her seferinde sorar. Görev
kaydedilemezse uygulama doğrudan `Run` anahtarına düşer. İstemiyorsanız Windows Başlangıç
Uygulamaları'ndan veya **Ayarlar** sekmesinden kapatabilirsiniz.

**Görev artık kendi oturum açma tetikleyicisine sahiptir.** Önceden tek başlatma
yolu `Run` kaydıydı: o kayıt herhangi bir sebeple kaybolduğunda (temizlik aracı,
profilin yeniden oluşturulması, kurulumun başka bir yönetici hesabıyla
yükseltilmesi) uygulama bir daha hiç açılmıyordu ve bunu söyleyen hiçbir şey
yoktu. Şimdi görev oturum açıldıktan 10 saniye sonra kendiliğinden çalışır;
`Run` kaydı yine yazılır, çünkü Windows Ayarları'ndaki anahtarı o gösterir. İki
yol da aynı görevi çalıştırdığı için ikinci kopya oluşmaz.

**Windows Ayarları'ndaki anahtar hâlâ belirleyicidir.** Oturum açma tetikleyicisi
uygulamayı `--autostart` ile başlatır; bu şekilde başlayan bir kopya, Windows
kaydı "kapalı" olarak işaretlemişse hiçbir şey yapmadan çıkar. Elle açılan bir
kopya bundan etkilenmez.

Ayar açıkken kayıt eksik ya da eski biçimdeyse (tetikleyicisi olmayan bir görev,
silinmiş bir görev) uygulama **her açılışta onu yeniden kurar**. Anahtarı Windows
Ayarları'ndan kapattıysanız bu onarım çalışmaz; o karar sizindir ve olduğu gibi
kalır.

## Ayarlar

`C:\ProgramData\DPI Bypass\`

| Dosya | İçerik |
| --- | --- |
| `settings.json` | Kapsam, DNS kipi, yöntem seçimi, Ping düşürme, Lunar Client reklam engeli, Vodafone ağ tercihleri ve hotspot tanılaması, başlangıç seçenekleri, pencere görünümü ve hareket tercihi, karşılama tercihi, tarama sırasında hız ölçümü |
| `networks.json` | Ağ başına öğrenilen yöntem belleği |
| `learned-domains.json` | Otomatik keşfin bulduğu engelli alan adları |
| `dns-snapshot.json` | Değiştirilmeden önceki DNS ayarlarınız |
| `latency-snapshot.json` | Ping düşürmenin değiştirdiği NIC özelliklerinin tam özgün değerleri ve işlem durumu |
| `latency-profiles.json` | Ağ + bağdaştırıcı + sürücü + hedef başına doğrulanmış ölçüm sonuçları (yalnız yerel, hash'li) |
| `logs\` | Yönetici motor helper'ının günlükleri (14 gün saklanır); GUI günlükleri `%LocalAppData%\DPI Bypass\logs` altındadır |

## Kaldırma

Ayarlar → Uygulamalar üzerinden normal şekilde kaldırılır. Kaldırma sırasında
özgün NIC ve DNS ayarlarınız geri yüklenir, hosts dosyasına yazılmış reklam
engeli bloğu silinir, oturum açma görevi silinir ve WinDivert sürücü servisi
kaldırılır.

## Rust ile yazılan parçalar

`native/` altında, dış bağımlılığı olmayan üç küçük Rust programı vardır:

- **`DpiBypass.Native.dll`** — Vodafone Sınırsız Modu'nun paket yolu. Açık
  bağlantıların *her* paketi buradan geçtiği için tek ağır döngü budur. Paketleri
  tek tek yerine 64'lük gruplar hâlinde alıp yollar. Yüklenemezse uygulama aynı işi
  yapan C# döngüsüne döner; iki döngünün aynı baytları ürettiği testle karşılaştırılır.
- **`DpiBypass.Recovery.exe`** — motor beklenmedik biçimde kapanırsa DNS'i geri
  yükleyen bekçi. Koruma açık kaldığı sürece bellekte durur; .NET sürümüne göre
  yaklaşık 50 MB daha az özel bellek kullanır.
- **`DpiBypass.Updater.exe`** — uygulama güncellenirken ekranda kalan pencere. Kurulum
  dosyasını yeniden doğrular, izin ister, ilerlemeyi gösterir ve uygulamayı yeniden açar.

DPI atlatma motoru C#'ta kaldı: sürücü ona bağlantı başına yalnızca ilk el sıkışma
paketini verir, dolayısıyla taşımanın ölçülebilir bir kazancı olmazdı.

## Kaynaktan derleme

Rust araç zinciri kuruluysa önce `native/` derlenir; kurulu değilse uygulama C#
karşılıklarıyla derlenir ve çalışır.

```powershell
cargo test --manifest-path native/Cargo.toml
Push-Location native; cargo build --release --target x86_64-pc-windows-msvc; Pop-Location
git clone https://github.com/ATOMGAMERAGA/DPI-Bypass-Windows.git
cd DPI-Bypass-Windows

./tools/fetch-windivert.ps1                          # sürücü dosyalarını indirir
dotnet test tests/DpiBypass.Tests/DpiBypass.Tests.csproj
./scripts/tests/install.tests.ps1                    # kurulum/güncelleme kararları
./scripts/tests/xaml-resources.tests.ps1             # arayüz kaynakları eksiksiz mi
dotnet publish src/DpiBypass.App/DpiBypass.App.csproj -c Release -o artifacts/publish
```

Üçü de CI hattında her derlemede çalışır.

Kurulum paketi için Inno Setup 6 gerekir:

```powershell
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" /DAppVersion=1.0.0.0 /DPublishDir=..\artifacts\publish installer\DpiBypass.iss
```

Logo dosyalarını yeniden üretmek için (Python + Pillow):

```bash
python3 tools/generate_assets.py assets/logo/source.png
```

### Proje yapısı

| Yol | İçerik |
| --- | --- |
| `src/DpiBypass.Core` | Paket motoru, DNS, operatör profilleri, otomatik ayarlama, gecikme ölçümü, hotspot tanılaması, denetim kanalı |
| `src/DpiBypass.App` | WPF arayüzü, tepsi simgesi, otomatik başlatma, komut satırı |
| `tests/DpiBypass.Tests` | Birim testleri |
| `installer/` | Inno Setup betiği; kurulum penceresini `SetupScreen.iss` çizer (`/PLAIN` klasik sayfaları gösterir) |
| `tools/` | Sürücü indirme ve logo üretme betikleri |
| `.github/workflows/` | Derleme, test ve sürüm yayınlama hattı |
| `.signpath/`, `scripts/signing.ps1` | Hangi dosyaların imzalanacağı ([docs/IMZALAMA.md](docs/IMZALAMA.md)) |

Motorun ana parçaları:

```
src/DpiBypass.Core/
  ProtectionService.cs        düzenleyici: saptama, arama, olay akışı
  ProtectionService.*.cs      aynı sınıfın ping, bekçi, hotspot ve rapor bölümleri
  Engine/BypassEngine.cs      paket yolu (WinDivert)
  Network/SmartQueue/         akıllı kuyruğu ne zaman açıp kapatacağına karar veren kısım
  Engine/HandshakeAssembler.cs iki pakete bölünen ClientHello'yu birleştirme
  Engine/HandshakeSender.cs   planı pakete dönüştürüp gönderme
  Engine/DesyncPlan.cs        stratejinin pakete uygulanması
  Engine/StrategyLibrary.cs   yöntem kataloğu
  Net/TlsClientHello.cs       ClientHello ayrıştırma
  Dns/DohResolver.cs          DNS-over-HTTPS çözümleyici
  Dns/DnsProxyServer.cs       yerel DNS köprüsü
  Dns/DnsConfigurator.cs      sistem DNS ayarları (ve geri alma)
  Apps/LunarAdBlock.cs        Lunar Client reklam/telemetri ad listesi ve eşleme
  Apps/HostsFileBlocklist.cs  hosts dosyasındaki işaretli blok (ve birebir geri alma)
  Network/IspProfile.cs       operatör profilleri
  Network/WindowsReceiveWindow.cs Windows'un indirme sınırını bulma ve kaldırma
  Network/LatencyOptimizer.cs eşli A/B turlarıyla ölç, uygula, doğrula, rollback et
  Network/LatencyComparison.cs bir adayın kabul/ret kuralı
  Network/LatencyStatistics.cs median, p95, p99, jitter, kayıp, bootstrap aralığı
  Network/LatencyProbe.cs     sıralı, ısınmalı ve sabit aralıklı RTT ölçümü
  Network/LatencyProfileStore.cs ağ + bağdaştırıcı + sürücü + hedef başına sonuç
  Network/Latency/            hedef çözümleme, müdahale kataloğu, deney koşucusu,
                              ortam örnekleyici, yük deneyi, QoS ve Traffic Guard
  Network/NetworkLoadSampler.cs ölçüm penceresinde hattın ne kadar meşgul olduğu
  Diagnostics/StrategyTuner.cs        gerçek bağlantı testleriyle yöntem arama
  Diagnostics/BlockedSiteDiscovery.cs yeni engelli siteleri ölçerek bulma
  MobileHotspot/MobileHotspotDiagnostics.cs salt-okunur bağlantı incelemesi
  MobileHotspot/HotspotLegacyMigration.cs eski alan adlarını güncel ayarlara taşıma
  Vodafone/HotspotTtlFix.cs               tek bağdaştırıcıda giden TTL'yi yeniden yazma
  Vodafone/TtlFixSettings.cs              TTL, koruma eşiği ve IPv6 seçeneği
  Vodafone/HotspotIpv6Policy.cs           hangi giden IPv6 paketinin düşürülebileceği
  Vodafone/MinecraftHandshakeSplit.cs     Minecraft giriş ve aktarım el sıkışmasını ikiye bölme
  Ipc/ControlServer.cs        uygulama ↔ komut satırı protokolü
```

### Sürümleme

`Directory.Build.props` içindeki `VersionPrefix` ana sürümü belirler; `main`
dalına yapılan her birleştirme, sonuna CI çalışma numarası eklenmiş yeni bir
sürüm (`1.0.0.42` gibi) olarak otomatik yayınlanır.

"Yeni güncelleme geldi" penceresinde ve yayın sayfasında görünen yenilikler
`YENILIKLER.md` dosyasından okunur; `main`'e birleştirmeden önce o listeyi güncelleyin.

## Sorun giderme

| Belirti | Bakılacak yer |
| --- | --- |
| Kısayola tıklıyorum, pencere açılmıyor | Uygulama zaten tepside çalışıyordur; kısayolu yeniden çalıştırmak çalışan kopyanın penceresini öne getirir. Yine açılmıyorsa `%LocalAppData%\DPI Bypass\logs\crash.log` ve o günün `.log` dosyasındaki "Açılış kararı" / "Görünürlük denetimi" satırlarına bakın |
| Uygulama çalışıyor ama hiçbir yerde görünmüyor | Bildirim alanı simgesi **^** okunun altında olabilir. `DpiBypass.exe --show` pencereyi her koşulda açar. Görev çubuğunda düğme var ama pencere yoksa `DpiBypass.exe --ui-selftest` neyin eksik olduğunu (ilk kare, DWM gizlemesi, ekran dışı konum) söyler ve `%LocalAppData%\DPI Bypass\logs\ui-diagnostics.log` dosyasına yazar |
| Görev çubuğunda düğme var, pencere hiç görünmüyor | Uygulama artık bunu kendisi fark ediyor: ilk kare çizilene kadar pencere "açıldı" sayılmaz, sınırlı sayıda kurtarma denemesi yapılır (öne getir → ekrana taşı → arka planı düz renge al → gerekirse pencereyi bir kez yeniden oluştur) ve hepsi başarısız olursa günlük klasörünü gösteren bir ileti çıkar. Günlükte "Pencere erişilemiyor" ve "Açılış izlemesi" satırlarına bakın |
| Kurulum bitince pencere bir an açılıp hemen kapanıyor | v1.0.0.51 ve öncesinde kurulum uygulamayı başlatıyor, tek satırlık komut da bir saniye sonra ikinci bir kopya başlatıyordu. Henüz açılmakta olan ilk kopya "buradayım" diyemediği için ikinci kopya onu kapalı sayıp kapatıyordu — ekranda görülen tam olarak budur. Sonraki sürümlerde açılmakta olan kopya durumunu baştan bildiriyor ve beklenip kapatılmıyor. Sürümü güncelleyin; sürerse günlükteki "Çalışan kopya henüz açılıyor" satırlarını bildirin |
| Uygulama açılırken donuyor, yaklaşık 40 saniye sonra kayboluyor | GUI açılış hataları `%LocalAppData%\DPI Bypass\logs\crash.log` dosyasına yazılır. DNS işlemleri ve kurtarma ayrı yönetici motor helper'ına aittir; GUI ilk pencereyi çizmek için DNS geri almasını beklemez. Bu günlük dosyasının içeriğini bildirin |
| Kurulumdan hemen sonra "yol bulunamadı" gibi bir hata çıkıyor | Kurulum, uygulamayı silmek üzere olduğu geçici klasörden başlatıyordu; uygulama artık her başlangıçta kendi klasörüne geçiyor ve yardımcı programları tam yolla çağırıyor. Güncel sürümde görülmemeli — görülüyorsa o günün günlüğündeki ilk iki satırı (sürüm, klasör, komut satırı) bildirin |
| `Kurulum 1 kodu ile sonlandı` | Inno Setup'ın "kurulum başlatılamadı" kodudur: kurulum betiği daha ilk adımda durmuştur. v1.0.0.47'de kurulum betiği, sihirbaz klasörü seçmeden önce `{app}` sabitini genişlettiği için hiçbir makinede kurulamıyordu; sonraki sürümlerde giderildi, tek satırlık komutu yeniden çalıştırmak yeter. Yine görürseniz komutun yazdırdığı `%TEMP%\dpibypass-setup-*.log` dosyasının son satırlarını bildirin |
| Kurulum "Installing / Please wait while Setup installs..." ekranında, ilerleme çubuğu bomboşken takılı kalıyor | Kurulum, ilk dosyayı yazmadan önce makinedeki kopyayı kapatır: uygulamayı DNS'i ve ağ kartı ayarlarını geri alsın diye birkaç kez çalıştırır ve her birinin bitmesini **süresiz** beklerdi. Bu çalıştırmalar gizli başlatıldığından ekrana gelen herhangi bir pencere — eski sürümlerde `--restore-hosts` komutuna işin yerine ana pencereyle yanıt verilmesi, yarım kaldırılmış bir kurulumda .NET'in "çalışma zamanı bulunamadı" kutusu, açılış hatası iletisi — kimsenin göremediği, kapatamadığı sonsuz bir bekleme demekti; görüntü de tam olarak budur: sıfırda duran bir çubuk. Artık her adımın bir süre sınırı var, sınırı aşan adım bırakılıp kuruluma devam edilir, ne beklendiği de çubuğun üstünde yazar; uygulama kurulum adına çalışırken hiçbir iletişim kutusu göstermez ve kendi süresi dolduğunda kendini sonlandırır. Sürerse `%TEMP%\dpibypass-setup-*.log` dosyasındaki "Gave up after" satırlarını bildirin |
| Pencere açılıyor ama içi boş / saydam görünüyor | Windows'ta *Ayarlar → Kişiselleştirme → Renkler → Saydamlık efektleri* kapalıysa ya da donanım hızlandırma yoksa uygulama düz renkli arka plana kendiliğinden geçer — pencere zaten açıkken de denetlenir. Geçmediyse günlükteki "Pencere arka planı" satırını bildirin |
| Pencere geç geliyor / bir süre boş duruyor | Çalışan kopya meşgulse elle açılan kısayol artık onu kapatmak yerine bekliyor, ve motor günlükleri arayüzü kilitlemeyecek şekilde toplu işleniyor. Sorun sürüyorsa günlükteki "Çalışan kopya meşgul" satırına bakın |
| Windows açılışında uygulama hiç başlamıyor | Başlatmanın tamamı tek bir `Run` kaydına bağlıydı; o kayıt silindiğinde açılışta hiçbir şey olmuyordu. Görev artık kendi oturum açma tetikleyicisiyle çalışır ve ayar açıkken eksik kayıt her açılışta yeniden kurulur. Sürümü güncelleyip **Ayarlar** sekmesinden "Windows ile başlat"ı bir kez kapatıp açın; günlükte "Autostart registration is incomplete" satırı onarımın yapıldığını söyler. Windows Ayarları → Uygulamalar → Başlangıç'ta anahtar kapalıysa uygulama bilerek başlamaz |
| Durum uzun süre "Başlatılıyor…" kalıyor | Her ağ bağdaştırıcısının DNS değişikliği ayrı bir `powershell.exe` idi; birkaç bağdaştırıcısı olan makinede bu tek başına bir dakikaya yaklaşıyordu. Artık hepsi tek çağrıda uygulanır ve durum satırı hangi adımda olduğunu yazar ("Ad çözümleme ayarlanıyor…", "Ağ sürücüsü açılıyor…"). Yine uzun sürüyorsa o günün günlüğündeki `DNS set to` satırının zaman damgasını bildirin |
| Fare tekerleği sayfayı kaydırmıyor / açılır liste kendiliğinden değişiyor | Liste veya açılır kutu üzerindeyken tekerlek sayfaya ulaşmıyordu, açılır kutular ise tekerleği seçim değiştirmek için kullanıyordu. Artık liste sonuna geldiğinde tekerlek sayfaya devredilir ve açılır kutu, listesi açık değilken tekerleğe hiç dokunmaz |
| "Başka bir kullanıcı oturumunda çalışıyor" | Koruma bilgisayar başına tek kopyadır. Diğer Windows oturumunda açık olan kopyayı kapatın |
| "Yönetici hakları gerekiyor" | Ağ işlemi için motor helper'ının yönetici onayını kabul edin; sürücü bu ayrı süreçte açılır |
| Durum "engel sürüyor" diyor | **Ağ ve yöntem** → *Yeniden tara*. Çalışan bulunmazsa DNS modunu veya kapsamı değiştirip yeniden deneyin |
| Tarayıcıda açılmıyor, uygulamada açılıyor | Kapsamı **Engelli siteler + tarayıcılar** yapın ve QUIC engellemesini açık bırakın |
| DNS bozuk kaldı | Uygulamayı bir kez çalıştırıp kapatın; `DpiBypass.exe restore-dns` de ayarları geri yükler |
| Telefon paylaşımında bazı sayfalar yarım yükleniyor | **DNS ve ayarlar → Vodafone Sınırsız Modu** → *Tanıla*. 1500 baytlık paketler geçmiyorsa rapor ölçülen parçalanmasız sınırı söyler; yalnızca belirti varsa bu sınıra yakın bir MTU denenip yeniden doğrulanmalıdır |
| Vodafone Sınırsız Modu kayıtlı ağımı tanımıyor | İki sebebi vardı ve ikisi de giderildi: ağ kimliği yalnız koruma çalışırken okunuyordu, ve eşleştirme erişim noktasının MAC adresini içeren parmak izine bakıyordu — telefon paylaşımı her açılışta yeni bir rastgele MAC dağıttığı için kayıt tanınmıyordu. Artık ağ adı da eşleştirilir, kayıt bu oturumun kimliğiyle güncellenir ve kart kayıtlı ağda "Aktif · \<ağ adı\>" der. Hâlâ tanımıyorsa **"Bu ağı kaydet"** ile bir kez kaydedin |
| Vodafone Sınırsız Modu açık ama bir şey değişmiyor | Windows'ta modun "açık" olması yetmez; kartta **"Aktif · \<ağ adı\> · TTL 65"** yazmalı ve düzeltilen paket sayacı artmalıdır. "Kurulamadı" diyorsa sebebi hemen yanında yazar: uygulamayı **yönetici olarak** çalıştırın ve kurulum klasöründeki WinDivert dosyalarının yerinde olduğunu doğrulayın. Ağ kayıtlı değilse **"Bu ağı kaydet"** deyin |
| Vodafone Sınırsız Modu açıkken internet var ama **hiçbir ad çözülmüyor** | Önceki hotspotun IPv6 DNS adresleri kalabiliyordu. Güncel sürüm, çalışan IPv6 yerel DNS sunucusunu kullanır veya kullanılamayan IPv6 DNS listesini temizler. Aynı bağdaştırıcıda hotspot değiştirildiğinde DNS yeniden uygulanır. Sürümü güncelleyip şifreli DNS açıkken "Bağlantıyı kontrol et" düğmesine basın. Ayar uygulanamazsa günlükte hata bildirilir; tanı raporu aynı sağlayıcının birden fazla satırı olsa da kaydedilir. |
| Sunucuya giriyorum ama **"Transferring to new server"** ekranında kalıyorum | Vodafone Sınırsız Modu girişin ilk paketini bölerek denetleyiciyi aşıyor, ama oyunun 1.20.5 ile gelen **aktarım** el sıkışması (sunucu sizi başka bir sunucuya devrettiğinde istemcinin açtığı yeni bağlantı) giriş el sıkışmasından tek bir bayt farklı olduğu hâlde bölme kapsamının dışındaydı; engel tam o adımda geri geliyordu. Artık ikisi de bölünüyor. Günlükte `Minecraft Java transfer handshake segmented` satırını görmelisiniz; yoksa kartta modun **"Aktif"** dediğini doğrulayın |
| Linux'ta çalışıyor, Windows'ta çalışmıyordu | Bir ara sürüm Windows tarafında TTL yeniden yazımını tamamen kaldırmış, anahtarı yalnız salt-okunur tanılamaya bağlamıştı. Mekanizma geri getirildi; iki sürüm de aynı TTL (65) ve aynı koruma eşiği (32) ile çalışır |
| Bağlantı arada bir kesiliyor, sonra kendiliğinden düzeliyor | Paket süzgeci bir sürücü hatasıyla kapanmış olabilir. Artık 15 saniyede bir denetlenip yeniden açılıyor ve kapalı olduğu sürece başlık **"Koruma duraklatıldı, yeniden açılıyor"** diyor. Günlükte "paket süzgeci" geçen satırlara bakın; sürekli tekrarlıyorsa o satırları bildirin |
| Uykudan sonra internet birkaç saniye açılmıyor | Uyanma artık algılanıyor: şifreli DNS bağlantı havuzu tazeleniyor, ad önbelleği boşaltılıyor ve ağ yeniden yoklanıyor. Sürüyorsa günlükteki "Uyanma algılandı" satırının olup olmadığını bildirin |
| Hiçbir site adı çözülmüyor | Yerel DNS sunucusu durmuş olabilir. Uygulama bunu fark edip yeniden kuruyor; kuramazsa şifreli DNS'i bırakıp ağın kendi çözümleyicilerini geri yüklüyor (günlükte "makinenin kendi çözümleyicileri geri yükleniyor"). Uygulama hiç çalışmıyorsa `DpiBypass.exe restore-dns` aynı işi yapar |
| Günlükler | **Günlük** sekmesi → *Klasörü aç*; GUI `%LocalAppData%\DPI Bypass\logs`, motor helper'ı `%ProgramData%\DPI Bypass\logs` |

## Yasal not

Bu araç, kullanıcının kendi internet bağlantısı üzerinde hangi paketlerin nasıl
biçimlendirileceğini belirlemesini sağlar; başkalarının sistemlerine erişmek,
kimlik doğrulamayı atlatmak veya trafiği izlemek için bir mekanizma içermez.
Bulunduğunuz yerdeki mevzuata uymak kullanıcının sorumluluğundadır.

## Code signing policy

> **Durum:** SignPath Foundation'a başvuruldu, onay bekleniyor. Onaylanana kadar
> yayınlanan dosyalar **imzasızdır** ve Windows "Bilinmeyen yayımcı" der. Hazırlık ve
> yapılacaklar: [docs/IMZALAMA.md](docs/IMZALAMA.md).

Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by
[SignPath Foundation](https://signpath.org/).

- **Committers, reviewers and approvers:** Atom (@atomvyn), GitHub:
  [ATOMGAMERAGA](https://github.com/ATOMGAMERAGA)
- Releases are built from this repository by
  [GitHub Actions](.github/workflows/build-and-release.yml), and every release is
  approved by hand before it is signed. Only this project's own files are signed.
- System changes (network driver, DNS, start with Windows) are described in this file,
  can be switched off in the app, and are undone by the uninstaller.

### Privacy

The app has no account, no telemetry and no advertising. It does not collect or send
personal data to its developer. To do its work it contacts these services, which see your
IP address as any site you visit does:

| Service | When | Policy |
| --- | --- | --- |
| Cloudflare, Google, Quad9 | Encrypted DNS lookups while protection is on; Cloudflare also to learn the public address of your line | [Cloudflare](https://developers.cloudflare.com/1.1.1.1/privacy/public-dns-resolver/) · [Google](https://developers.google.com/speed/public-dns/privacy) · [Quad9](https://quad9.net/privacy/policy/) |
| Discord, sites on the protected list, and Instagram or YouTube if you open the alpha experiments | Tests of whether they open | [Discord](https://discord.com/privacy) |
| Team Cymru (over DNS) | Finding out which operator you use | [Team Cymru](https://www.team-cymru.com/privacy) |
| Cloudflare | Speed measurement, only when you start it and Discord cannot serve it | [Cloudflare](https://www.cloudflare.com/privacypolicy/) |
| GitHub | Looking for a new version; can be switched off | [GitHub](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement) |

## Lisans

Bu depodaki kod [LICENSE](LICENSE) dosyasındaki koşullara tabidir. Birlikte
dağıtılan üçüncü taraf bileşenler ve lisansları
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) dosyasında listelenmiştir.
