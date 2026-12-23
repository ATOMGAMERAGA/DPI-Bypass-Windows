# Uygulamayı imzalamak

Windows, imzasız bir programda "Bilinmeyen yayımcı" yazar. Bunu kaldıran şey bir imza
sertifikasıdır. [SignPath Foundation](https://signpath.org/) açık kaynak projelere bunu
ücretsiz verir. Başvuru gönderildi; bu sayfa onay gelince yapılacakları anlatır.

Depo tarafı hazır: aşağıdaki iki değer eklendiği anda sürümler kendiliğinden imzalanır.
Eklenene kadar her şey bugünkü gibi, imzasız çalışır.

## Önce bilmen gerekenler

- **Yayımcı adı "SignPath Foundation" görünür.** Sertifika onların adına verilir. "Atom
  (@atomvyn)" adı dosya özelliklerinde, kurulumda ve uygulamanın içinde yazar. İzin
  penceresinde kendi adının çıkması için kendi adına ücretli bir sertifika gerekir.
- **Mavi SmartScreen uyarısı ilk günlerde yine çıkabilir.** Windows yeni bir imzaya
  indirildikçe güvenir. "Bilinmeyen yayımcı" yazısı ise ilk imzalı sürümde kalkar.
- **Başvuru reddedilebilir.** SignPath'in güvenlik araçları için ayrı koşulları var.
  Reddedilirse uygulama bugünkü gibi imzasız çalışmaya devam eder.

## Onay gelince yapacakların

1. **İki adımlı doğrulama:** Hem GitHub hem SignPath hesabında aç. SignPath bunu şart koşar.
2. **SignPath'te proje:** Kısa adı (slug) `DPI-Bypass-Windows` olsun. Onlar başka bir ad
   verdiyse not al, 5. adımda lazım olacak.
3. **SignPath'te iki "artifact configuration" ekle.** İçeriklerini bu depodan kopyala:
   - kısa adı `app-files` → [`.signpath/app-files.xml`](../.signpath/app-files.xml)
   - kısa adı `setup` → [`.signpath/setup.xml`](../.signpath/setup.xml)

   İmza kurallarının (signing policy) kısa adları `test-signing` ve `release-signing`
   olmalı.
4. **GitHub bağlantısı:** SignPath'in GitHub uygulamasını bu depoya kur ve SignPath
   projesinde "Trusted build system" olarak GitHub.com'u seç.
5. **GitHub'da** depo → *Settings* → *Secrets and variables* → *Actions*:
   - *Secrets* altında `SIGNPATH_API_TOKEN`: SignPath'te oluşturduğun API anahtarı. Bu
     anahtarı sohbete, dosyaya ya da başka bir yere yazma.
   - *Variables* altında `SIGNPATH_ORGANIZATION_ID`: SignPath'teki kuruluş numarası.
   - Projenin kısa adı farklıysa *Variables* altında `SIGNPATH_PROJECT_SLUG`.
6. **Dene:** depo → *Actions* → *build-and-release* → *Run workflow*. Bu, deneme
   sertifikasıyla imzalar ve hiçbir şey yayınlamaz.

SignPath'in ekranlarındaki adlar zamanla değişebilir; takılırsan onların
[GitHub sayfasına](https://docs.signpath.io/trusted-build-systems/github) bak.

## Her yeni sürümde

Sürüm yayınlanırken SignPath sana **iki kez** onay sorar: önce programın dosyaları, birkaç
dakika sonra kurulum dosyası. Her biri için iki saatin var. Süre dolarsa ya da
reddedersen sürüm yayınlanmaz; *Actions* sayfasından yeniden başlatabilirsin.

## Neler imzalanır

Yalnızca bu projenin kendi dosyaları ve kurulum dosyası. WinDivert sürücüsü kendi
yapımcısının, .NET dosyaları Microsoft'un imzasını taşır; onlara dokunulmaz. Liste
`.signpath/app-files.xml` içindedir ve `scripts/signing.ps1` her derlemede doğruluğunu
denetler. Kaldırma programı (`unins000.exe`) kurulum sırasında oluştuğu için imzasız kalır.
