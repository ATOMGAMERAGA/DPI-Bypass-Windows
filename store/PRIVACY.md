# DPI Bypass gizlilik politikası (Microsoft Store sürümü)

Son güncelleme: 1 Ocak 2027 · Yayıncı: Atomvyn (Atom) · [English](#privacy-policy-microsoft-store-version)

DPI Bypass'ın hesabı, reklamı ve kullanım takibi yoktur. Geliştiriciye hiçbir veri göndermez;
geliştiricinin veri topladığı bir sunucu yoktur.

## Ağ sürücüsü ne görür

Uygulama WinDivert adlı ağ sürücüsünü kullanır. Koruma açıkken sürücü, bilgisayarından çıkan
bağlantıların ilk paketlerini ve site adı (DNS) sorgularını uygulamaya verir. Uygulama bunları
bilgisayarında değiştirip yoluna gönderir. Paketlerin içeriği kaydedilmez ve kimseye iletilmez.
Ping düşürme açıkken gönderilen paketler sıraya konur, içerikleri okunmaz. Vodafone modu açıkken,
kaydettiğin ağda bilgisayarından çıkan paketlerin TTL değeri değiştirilir; bu da kimseye iletilmez.

## Uygulamanın konuştuğu servisler

Bu servisler, ziyaret ettiğin her site gibi IP adresini görür.

| Servis | Ne zaman | Politika |
| --- | --- | --- |
| Cloudflare, Google, Quad9 | Koruma açıkken şifreli DNS sorguları. Cloudflare'e ayrıca hattının dış adresi sorulur | [Cloudflare](https://developers.cloudflare.com/1.1.1.1/privacy/public-dns-resolver/) · [Google](https://developers.google.com/speed/public-dns/privacy) · [Quad9](https://quad9.net/privacy/policy/) |
| Discord ve koruma listendeki siteler | Açılıp açılmadıklarını denerken | [Discord](https://discord.com/privacy) |
| Team Cymru (DNS üzerinden) | Hangi operatörü kullandığını bulurken | [Team Cymru](https://www.team-cymru.com/privacy) |
| Discord ya da Cloudflare | Hız ölçümünü sen başlatınca | [Discord](https://discord.com/privacy) · [Cloudflare](https://www.cloudflare.com/privacypolicy/) |

Uygulamayı Microsoft Store kurar ve günceller; bunun için
[Microsoft'un gizlilik bildirimi](https://privacy.microsoft.com/privacystatement) geçerlidir.

## Bilgisayarında saklananlar

Hepsi yalnızca bilgisayarında durur:

- ayarların ve eklediğin siteler,
- bağlandığın ağların adı ve modeme ait bir kimlik (hangi yöntemin nerede çalıştığını ve Vodafone modunu nerede açtığını hatırlamak için),
- korunduğu görülen en çok 200 alan adı,
- ping ölçümleri,
- 14 günlük uygulama günlüğü (denenen sitelerin adları geçebilir).

Yerleri: `%ProgramData%\DPI Bypass` ve `%LocalAppData%\DPI Bypass`. Uygulamayı kaldırdığında
`%ProgramData%\DPI Bypass` klasörü kalabilir; elle silebilirsin.

Sorun bildirirken kopyaladığın rapor, sen bir yere yapıştırmadıkça hiçbir yere gitmez.

## İletişim

[GitHub Issues](https://github.com/ATOMGAMERAGA/DPI-Bypass-Windows/issues). Bu sayfa değişirse
üstteki tarih de değişir.

---

# Privacy policy (Microsoft Store version)

Last updated: 1 January 2027 · Publisher: Atomvyn (Atom)

DPI Bypass has no account, no advertising and no usage tracking. It sends no data to its
developer, and the developer runs no server that collects any.

## What the network driver sees

The app uses the WinDivert network driver. While protection is on, the driver hands the app the
first packets of outgoing connections and the site name (DNS) lookups of your PC. The app
changes them on your PC and sends them on. Packet contents are not recorded and are not passed
to anyone. While ping lowering is on, outgoing packets are queued without their contents being read.
While the Vodafone mode is on, the TTL of packets leaving your PC on the network you registered is
changed; nothing about that is passed to anyone either.

## Services the app talks to

Like any site you visit, these services see your IP address.

| Service | When | Policy |
| --- | --- | --- |
| Cloudflare, Google, Quad9 | Encrypted DNS lookups while protection is on; Cloudflare also tells the app the public address of your line | [Cloudflare](https://developers.cloudflare.com/1.1.1.1/privacy/public-dns-resolver/) · [Google](https://developers.google.com/speed/public-dns/privacy) · [Quad9](https://quad9.net/privacy/policy/) |
| Discord and the sites on your protection list | Testing whether they open | [Discord](https://discord.com/privacy) |
| Team Cymru (over DNS) | Finding out which provider you use | [Team Cymru](https://www.team-cymru.com/privacy) |
| Discord or Cloudflare | When you start a speed measurement | [Discord](https://discord.com/privacy) · [Cloudflare](https://www.cloudflare.com/privacypolicy/) |

The Microsoft Store installs and updates the app, under
[Microsoft's privacy statement](https://privacy.microsoft.com/privacystatement).

## What is kept on your PC

All of it stays on your PC: your settings and the sites you added; the names of the networks you
used and an identifier of their router, to remember which method worked where and where you turned the Vodafone mode on; up to 200 domain
names that were seen to need protection; ping measurements; and 14 days of the app's log, which may name the sites that were tested.

The folders are `%ProgramData%\DPI Bypass` and `%LocalAppData%\DPI Bypass`. The first may remain
after you uninstall the app; you can delete it.

A problem report that you copy goes nowhere unless you paste it somewhere.

## Contact

[GitHub Issues](https://github.com/ATOMGAMERAGA/DPI-Bypass-Windows/issues). When this page
changes, so does the date at the top.
