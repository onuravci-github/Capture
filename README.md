<img src="Assets/Capture-512.png" width="128" alt="Capture icon">

# Capture

**English** · [Turkish](#turkish)

Capture is a lightweight screen recorder and screenshot tool for Windows by **Creaps**. It waits in the system tray, records
the screen, a window, an area or just audio with one shortcut, and opens a small editor where you trim the clip and save it.
Recording runs on the graphics card when one is available, so even 1440p at 60 fps stays smooth.

![Main window](docs/main-en.png)

## Features

- **Sources:** all screens, one screen, a single window, a selected area, or audio only.
- **Audio:** microphone and system audio (WASAPI), recorded together and aligned to the video.
- **Hardware encoding:** NVIDIA NVENC, AMD AMF or Intel Quick Sync is detected automatically; x264 on the processor otherwise.
  Screen capture uses Desktop Duplication (`ddagrab`), so frames stay on the GPU.
- **Trim and save:** after you stop, a review window lets you play, trim the start and end, and save as MP4, MKV, WebM, MOV,
  GIF, a PNG frame, MP3, M4A, WAV, FLAC, OGG or Opus. "Fast" mode cuts without re-encoding in seconds.
- **Open in Cutline:** sends the recording straight to the Cutline video editor (if Cutline is installed).
- **Screenshots:** freezes the screen, lets you select (and rotate) an area and draw on it: arrow, line, rectangle, ellipse,
  pen, highlighter, text, numbered steps and pixelate. Copy to the clipboard or save as PNG/JPEG.
- **HDR displays:** with Windows HDR on, recordings and screenshots look the way the screen does: the HDR desktop is
  captured in floating point and converted on the graphics card, mapping Windows' *SDR content brightness* to white and
  rolling bright highlights off softly. Optional *Record HDR (HDR10)* (Settings, shown only on an HDR display) records
  HEVC 10-bit with HDR10 (BT.2020 PQ) instead.
- **Stays out of the picture:** the recording indicator, countdown and area frame are excluded from the recording.
- **Its own notifications:** after a screenshot or a saved recording, a small polaroid-style card shows a thumbnail of the
  shot with *Open*, *Copy*, *Show in folder* and *Open in Cutline*. It never takes focus, stays quiet while a fullscreen app or
  game runs or Focus Assist / Do Not Disturb is on, and can be turned off in Settings.
- **Global shortcuts** (changeable): `Ctrl+Alt+R` start/stop, `Ctrl+Alt+A` audio only, `Ctrl+Alt+K` show window,
  `Alt+A` screenshot.
- **English / Turkish** interface, chosen from the Windows language on first start and changeable in Settings.

| Review and trim | Screenshot editor |
|---|---|
| ![Review window](docs/review-en.png) | ![Screenshot editor](docs/screenshot-editor-en.png) |

| Settings | Notification |
|---|---|
| ![Settings](docs/settings-en.png) | ![Notification](docs/notification-en.png) |

## System requirements

- Windows 10 or 11, 64-bit.
- **Windows 10 version 2004 (May 2020 Update) or newer** for keeping Capture's own indicator, countdown and area frame out of
  recordings and screenshots. On older versions recording works, but these small windows can appear in the video.
- .NET 10 Desktop Runtime (the installer downloads it from Microsoft if it is missing).
- A graphics card with NVENC, AMF or Quick Sync is recommended; without one, x264 on the processor is used.
- **Frame generation (DLSS Frame Generation, FSR, AFMF):** the generated in-between frames are usually made in a way
  Windows' screen capture can't see, so a game rendering 30 fps and shown at 60 records as about 30-40 different frames
  per second. Capture measures this after each recording and says so in the review window. It does not hook into games
  (that would risk anti-cheat problems).
- Memory, measured on Windows 10 (2560×1440 screen, 60 fps, NVENC, microphone + system audio):

| State | Capture | ffmpeg (recording only) |
|---|---|---|
| Waiting in the tray | 5–15 MB working set (about 60 MB private) | – |
| Recording | about 90 MB | about 270 MB* |
| Review window open after recording | about 170 MB | – |

\* Most of ffmpeg's working set is its shared libraries; the actual extra memory is lower.

## Installation

1. Download `Capture-0.0.3-Setup.exe` from the [Releases](../../releases) page and run it.
2. The installer is not signed, so Windows SmartScreen may say *"Windows protected your PC"*.
   Click **More info → Run anyway**.
3. The Creaps Installer installs Capture for your user only (no administrator rights) into
   `%LOCALAPPDATA%\Programs\Creaps\Capture`, adds a Start menu shortcut (and a desktop shortcut if you leave it ticked) and installs
   the .NET 10 Desktop Runtime from Microsoft if it is missing. ffmpeg is included.

**Updates:** Capture checks GitHub for a new version once a day (Settings → Updates, can be turned off) and shows a small
notification with what's new; *Update* downloads, verifies and installs it, then starts Capture again. Only the version
request is sent, nothing else.

Uninstall from *Settings → Apps*. Your recordings are never deleted; settings are deleted only if you tick
*Also delete my settings and data*.

## Optional components

- **ffmpeg** is included in the installer. If it is missing (for example when building from source), Capture downloads an
  official build once from [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds) into `%LOCALAPPDATA%\Creaps\ffmpeg`
  (about 90 MB). Cutline and Alchemy use the same folder. Capture also finds ffmpeg on `PATH`.
- **Cutline** (video editor) enables the *Open in Cutline* button. Without it the button is disabled.

## Where things are stored

| What | Where |
|---|---|
| Settings and log | `%APPDATA%\Creaps\Capture` |
| Temporary recording parts (deleted after saving or closing) | `%LOCALAPPDATA%\Creaps\Capture` |
| Recordings and screenshots | `Videos\Capture Recordings` by default (changeable in Settings) |

Settings of the older recorder (`%LOCALAPPDATA%\KesitKayit`) are copied on first start; the old folder is left in place.
If you used the old recorder, its existing recordings folder in `Videos` keeps being used.

## Building from source

Requirements: .NET 10 SDK; for the installer, `creaps-pack.exe` from the Creaps Installer repo (cloned next to this one, or
set `CREAPS_PACK` to its path).

- `Build.cmd`: builds into `App\Capture.exe` (works even while Capture is running). Log: `build.log`.
- `Package.cmd`: publishes a release build and creates `Dist\Capture-0.0.3-Setup.exe` and its `.sha256`. Put ffmpeg (`ffmpeg.exe`,
  `ffprobe.exe` and their DLLs) into `deps\ffmpeg\` first; if that folder is empty it is taken from `%LOCALAPPDATA%\Creaps\ffmpeg`.

Or by hand: `dotnet build Capture.csproj -c Release`.

## Licenses

- Capture: © 2026 Onur AVCI. All rights reserved. See [LICENSE](LICENSE).
- [FFmpeg](https://ffmpeg.org) is included as separate programs (`ffmpeg.exe`, `ffprobe.exe` and DLLs) under the
  **GNU GPL v3**. Capture runs them as external processes. FFmpeg source code: <https://ffmpeg.org/download.html>.
  Both the bundled and the downloaded build are the win64 *gpl-shared* build from
  [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds).
- **Exact FFmpeg source of the bundled build:** `ffmpeg version n9.1-55-g7b14643730` = FFmpeg commit [7b14643730](https://github.com/FFmpeg/FFmpeg/tree/7b14643730) on the `release/9.1` branch; build scripts: [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds). The GPL v3 text ships next to it as `ffmpeg\LICENSE.txt`.
- [NAudio](https://github.com/naudio/NAudio): MIT License.
- [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) (Direct3D 11 / DXGI / D3DCompiler bindings for the HDR capture) and
  [SharpGen.Runtime](https://github.com/SharpGenTools/SharpGenTools): MIT License.

---

<a name="turkish"></a>

# Türkçe

[English](#capture) · **Türkçe**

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
- **Ekran görüntüsü:** ekranı dondurur, bir alan seçtirip (döndürülebilir) üstüne çizdirir: ok, çizgi, dikdörtgen, elips,
  kalem, vurgulayıcı, yazı, numaralı adımlar ve pikselleştirme. Panoya kopyala ya da PNG/JPEG kaydet.
- **HDR ekranlar:** Windows HDR açıkken kayıtlar ve ekran görüntüleri ekranda göründüğü gibi olur: HDR masaüstü kayan
  noktalı olarak yakalanır ve ekran kartında dönüştürülür; Windows'un *SDR içerik parlaklığı* beyaz kabul edilir, çok parlak
  yerler yumuşakça beyaza geçer. İsteğe bağlı *HDR kaydet (HDR10)* (Ayarlar, yalnız HDR ekranda görünür) bunun yerine HDR10
  (BT.2020 PQ) ile HEVC 10 bit kaydeder.
- **Görüntüye girmez:** kayıt göstergesi, geri sayım ve alan çerçevesi kayda girmez.
- **Kendi bildirimi:** ekran görüntüsünden ya da kaydı kaydettikten sonra polaroid görünümlü küçük bir kart, çekilen görüntünün
  küçük resmini *Aç*, *Kopyala*, *Klasörde göster* ve *Cutline'da aç* düğmeleriyle gösterir. Odağı hiç almaz, tam ekran bir
  uygulama ya da oyun açıkken veya Odaklanma Yardımı / Rahatsız Etmeyin açıkken susar, Ayarlar'dan kapatılabilir.
- **Genel kısayollar** (değiştirilebilir): `Ctrl+Alt+R` başlat/durdur, `Ctrl+Alt+A` yalnız ses, `Ctrl+Alt+K` pencereyi göster,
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
