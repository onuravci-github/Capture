<img src="Assets/Capture-512.png" width="128" alt="Capture icon">

# Capture

[English](README.md) · **Türkçe**

Capture, **Creaps**'in Windows için hafif ekran kaydedicisi ve ekran görüntüsü aracıdır. Sistem tepsisinde bekler; ekranı, bir
pencereyi, seçilen bir alanı ya da yalnız sesi tek kısayolla kaydeder ve kaydı kırpıp kaydettiğin küçük bir düzenleyici açar.
Ekran kartı varsa kayıt ekran kartında yapılır; 1440p 60 fps bile akıcı kalır.

![Ana pencere](docs/main-tr.png)

## Özellikler

- **Kaynaklar:** tüm ekranlar, tek ekran, tek pencere, seçilen alan ya da yalnız ses.
- **Ses:** mikrofon ve sistem sesi (WASAPI) birlikte kaydedilir ve videoya hizalanır.
- **Donanım kodlama:** NVIDIA NVENC, AMD AMF ya da Intel Quick Sync kendiliğinden bulunur; yoksa işlemcide x264.
  Ekran yakalama Desktop Duplication (`ddagrab`) ile yapılır, kareler ekran kartında kalır.
- **Kırp ve kaydet:** durdurunca açılan pencerede oynatır, baştan/sondan kırpar ve MP4, MKV, WebM, MOV, GIF, PNG kare, MP3, M4A,
  WAV, FLAC, OGG ya da Opus olarak kaydedersin. "Hızlı" kip yeniden kodlamadan saniyeler içinde keser.
- **Cutline'da aç:** kaydı doğrudan Cutline video düzenleyicisine gönderir (Cutline kuruluysa).
- **Ekran görüntüsü:** ekranı dondurur; bir alan (döndürülebilir), serbest bir şekil (dışı saydam) ya da tam ekran
  seçtirip üstüne çizdirir: ok, çizgi, dikdörtgen, elips,
  kalem, vurgulayıcı, yazı, numaralı adımlar ve pikselleştirme. Panoya kopyala ya da PNG/JPEG kaydet.
  Çizimler hangi araç seçili olursa olsun sürüklenerek taşınır (`Ctrl`, Mac'te `⌘` basılıyken taşıma ile çizme yer değiştirir).
- **Her seferinde temiz başlangıç:** ekran görüntüsü biçimi, araç (dikdörtgen), renk, kayıt kaynağı ve alanı standart seçimlere döner; kalınlık ayarladığın gibi kalır.
  Ayarlar'daki *Son seçimlerimi hatırla* bunları saklar.
- **HDR ekranlar:** Windows HDR açıkken kayıtlar ve ekran görüntüleri ekranda göründüğü gibi olur: HDR masaüstü kayan
  noktalı olarak yakalanır ve ekran kartında dönüştürülür; Windows'un *SDR içerik parlaklığı* beyaz kabul edilir, çok parlak
  yerler yumuşakça beyaza geçer. İsteğe bağlı *HDR kaydet (HDR10)* (Ayarlar, yalnız HDR ekranda görünür) bunun yerine HDR10
  (BT.2020 PQ) ile HEVC 10 bit kaydeder.
- **Görüntüye girmez:** kayıt göstergesi, geri sayım ve alan çerçevesi kayda girmez.
- **Kendi bildirimi:** ekran görüntüsünden ya da kaydı kaydettikten sonra polaroid görünümlü küçük bir kart, çekilen görüntünün
  küçük resmini *Aç*, *Kopyala*, *Klasörde göster* ve *Cutline'da aç* düğmeleriyle gösterir. Odağı hiç almaz, tam ekran bir
  uygulama ya da oyun açıkken veya Odaklanma Yardımı / Rahatsız Etmeyin açıkken susar, Ayarlar'dan kapatılabilir.
- **Genel kısayollar** (değiştirilebilir): `Alt+X` başlat/durdur (alan kaydında önce alanı gösterir, `Enter` ya da `Alt+X` bekler), `Ctrl+Alt+A` yalnız ses, `Ctrl+Alt+K` pencereyi göster,
  `Alt+A` ekran görüntüsü.
- **English / Türkçe** arayüz: ilk açılışta Windows diline göre seçilir, Ayarlar'dan değiştirilir.

| Kırp ve kaydet | Ekran görüntüsü düzenleyicisi |
|---|---|
| ![Kayıt düzenleme](docs/review-tr.png) | ![Ekran görüntüsü düzenleyicisi](docs/screenshot-editor-tr.png) |

| Ayarlar | Bildirim |
|---|---|
| ![Ayarlar](docs/settings-tr.png) | ![Bildirim](docs/notification-tr.png) |

## Sistem gereksinimleri

- Windows 10 ya da 11, 64 bit.
- Capture'ın kendi göstergesinin, geri sayımının ve alan çerçevesinin kayda ve ekran görüntüsüne girmemesi için
  **Windows 10 sürüm 2004 (Mayıs 2020 güncellemesi) ya da daha yenisi**. Daha eski sürümlerde kayıt çalışır ama bu küçük
  pencereler videoda görünebilir.
- .NET 10 Desktop Runtime (eksikse kurulum Microsoft'tan indirir).
- NVENC, AMF ya da Quick Sync destekli bir ekran kartı önerilir; yoksa işlemcide x264 kullanılır.
- **Kare üretimi (DLSS Frame Generation, FSR, AFMF):** üretilen ara kareler genelde Windows'un ekran yakalamasının göremediği
  bir yolla yapılır; 30 kare çizip 60 gösteren bir oyun saniyede yaklaşık 30-40 farklı kareyle kaydedilir. Capture bunu her
  kayıttan sonra ölçer ve düzenleme penceresinde söyler. Oyunlara kanca atmaz (hile önleme sorunlarına yol açabilir).
- Bellek, Windows 10'da ölçüldü (2560×1440 ekran, 60 fps, NVENC, mikrofon + sistem sesi):

| Durum | Capture | ffmpeg (yalnız kayıtta) |
|---|---|---|
| Tepside beklerken | 5–15 MB çalışma kümesi (yaklaşık 60 MB özel bellek) | – |
| Kayıt sırasında | yaklaşık 90 MB | yaklaşık 270 MB* |
| Kayıttan sonra düzenleme penceresi açıkken | yaklaşık 170 MB | – |

\* ffmpeg'in çalışma kümesinin çoğu paylaşılan kitaplıklarıdır; gerçek ek bellek daha azdır.

## Kurulum

1. [Releases](../../releases) sayfasından `Capture-0.0.3-Setup.exe` dosyasını indirip çalıştır.
2. Kurulum dosyası imzasız olduğu için Windows SmartScreen *"Windows bilgisayarınızı korudu"* diyebilir.
   **Ek bilgi → Yine de çalıştır**'a tıkla.
3. Creaps Kurulum, Capture'ı yalnız senin kullanıcın için (yönetici izni istemeden) `%LOCALAPPDATA%\Programs\Creaps\Capture`
   klasörüne kurar, Başlat menüsüne (işaretli bırakırsan masaüstüne de) kısayol koyar ve eksikse .NET 10 Desktop Runtime'ı
   Microsoft'tan kurar. ffmpeg içindedir.

**Güncellemeler:** Capture günde bir kez GitHub'da yeni sürüm olup olmadığına bakar (Ayarlar → Güncellemeler, kapatılabilir) ve
yenilikleri gösteren küçük bir bildirim açar; *Güncelle* yeni sürümü indirir, doğrular, kurar ve Capture'ı yeniden başlatır.
Sürüm isteğinden başka hiçbir şey gönderilmez.

*Ayarlar → Uygulamalar*'dan kaldırılır. Kayıtların hiçbir zaman silinmez; ayarlar yalnız *Ayarlarımı ve verilerimi de sil*
işaretlenirse silinir.

## Mac'te Capture

- Sürüm sayfasından `Capture-<sürüm>-Mac-arm64.dmg` (Apple Silicon: M1 ve sonrası) ya da `Capture-<sürüm>-Mac-x64.dmg` (Intel) dosyasını indir,
  aç ve Capture'ı Uygulamalar'a sürükle. macOS 14 veya sonrası gerekir. ffmpeg içindedir.
- Capture'ın henüz ücretli Apple sertifikası yok, bu yüzden macOS ilk açılışta durdurur: **Bitti**'yi seç, sonra
  **Sistem Ayarları → Gizlilik ve Güvenlik → Yine de Aç**. macOS güncellemeden sonra yeniden sorabilir.
- macOS ekranı ve kullanırsan mikrofonu kaydetmek için izin ister. İzin verdikten sonra kayıt başlamazsa Capture'dan bir kez çıkıp yeniden aç.
  Güncellemeden sonra macOS ekran iznini unutabilir: **Gizlilik ve Güvenlik → Ekran ve Sistem Sesi Kaydı** bölümünde Capture'ı kapatıp yeniden aç.
- Capture menü çubuğunda durur. Bütün ekranları, tek ekranı, bir pencereyi, bir alanı ya da yalnız sesi kaydeder; sistem sesi ve mikrofonla.
  Üzerine çizebileceğin ekran görüntüleri de alır. Kısayollar ayarlarından değişir.
- Ayarlar ve günlük: `~/Library/Application Support/Creaps/Capture`. Mac sürümü `Mac/` klasöründe (Avalonia ve küçük bir Swift kaydedici); `Mac/package.sh` onu Mac'te paketler.

## İsteğe bağlı bileşenler

- **ffmpeg** kurulum dosyasının içindedir. Eksikse (örneğin kaynaktan derlendiğinde) Capture resmî bir yapıyı
  [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds) sayfasından bir kez `%LOCALAPPDATA%\Creaps\ffmpeg` klasörüne indirir
  (yaklaşık 90 MB). Cutline ve Alchemy de aynı klasörü kullanır. `PATH`'teki ffmpeg de bulunur.
- **Cutline** (video düzenleyici) kuruluysa *Cutline'da aç* düğmesi açılır; değilse düğme kapalıdır.

## Dosyaların yeri

| Ne | Nerede |
|---|---|
| Ayarlar ve günlük | `%APPDATA%\Creaps\Capture` |
| Geçici kayıt parçaları (kaydedince ya da kapatınca silinir) | `%LOCALAPPDATA%\Creaps\Capture` |
| Kayıtlar ve ekran görüntüleri | Varsayılan `Videolar\Capture Kayıtları` (Ayarlar'dan değişir) |

Eski "Kayıt" uygulamasının ayarları (`%LOCALAPPDATA%\KesitKayit`) ilk açılışta kopyalanır; eski klasör yerinde kalır.
Eski uygulamayı kullandıysan var olan `Videolar\Kesit Kayıtları` klasörü kullanılmaya devam eder.

## Kaynaktan derleme

Gerekenler: .NET 10 SDK; kurulum dosyası için Creaps Installer deposundaki `creaps-pack.exe` (bu deponun yanına klonlanmış ya da
yolu `CREAPS_PACK` ortam değişkeninde).

- `Build.cmd`: `App\Capture.exe` olarak derler (Capture açıkken bile). Günlük: `build.log`.
- `Package.cmd`: yayın derlemesi yapar ve `Dist\Capture-0.0.3-Setup.exe` ile `.sha256` dosyasını üretir. Önce ffmpeg'i (`ffmpeg.exe`, `ffprobe.exe` ve
  DLL'leri) `deps\ffmpeg\` klasörüne koy; klasör boşsa `%LOCALAPPDATA%\Creaps\ffmpeg` klasöründen alınır.

Elle: `dotnet build Capture.csproj -c Release`.

## Lisanslar

- Capture: © 2026 Onur AVCI. Tüm hakları saklıdır. Bkz. [LICENSE](LICENSE).
- [FFmpeg](https://ffmpeg.org) ayrı programlar olarak (`ffmpeg.exe`, `ffprobe.exe` ve DLL'ler) **GNU GPL v3** lisansıyla
  dağıtılır. Capture onları dış süreç olarak çalıştırır. FFmpeg kaynak kodu: <https://ffmpeg.org/download.html>.
  Gömülü ve indirilen yapı aynıdır: [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds) win64 *gpl-shared*.
- [NAudio](https://github.com/naudio/NAudio): MIT lisansı.
- [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) (HDR yakalama için Direct3D 11 / DXGI / D3DCompiler) ve
  [SharpGen.Runtime](https://github.com/SharpGenTools/SharpGenTools): MIT lisansı.
- **Gömülü yapının tam FFmpeg kaynağı:** `ffmpeg version n9.1-55-g7b14643730` = `release/9.1` dalındaki FFmpeg commit'i [7b14643730](https://github.com/FFmpeg/FFmpeg/tree/7b14643730); derleme betikleri: [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds). GPL v3 metni yanında `ffmpeg\LICENSE.txt` olarak gelir.
- Mac sürümü: .NET çalışma ortamı, [Avalonia](https://avaloniaui.net), SkiaSharp ve HarfBuzzSharp: MIT lisansı; [Inter](https://rsms.me/inter/) yazı tipi: SIL Open Font License 1.1;
  ayrı programlar olarak **GNU GPL v3** lisanslı FFmpeg 9.1, derleme: [Martin Riedl](https://ffmpeg.martin-riedl.de) ([derleme betiği](https://git.martin-riedl.de/ffmpeg/build-script)), kaynak: <https://ffmpeg.org/releases/ffmpeg-9.1.tar.xz>.
