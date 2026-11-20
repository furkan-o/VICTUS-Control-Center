# VICTUS Control Center

[![Platform](https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?style=flat-square)](https://learn.microsoft.com/windows/apps/winui/winui3/)
[![Framework](https://img.shields.io/badge/.NET-11.0%20%7C%20WinUI%203-512BD4?style=flat-square)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/License-PolyForm%20Noncommercial%201.0.0-E92E63?style=flat-square)](./LICENSE)

**EN** | **[TR (Türkçe Kılavuz)](#türkçe--victus-control-center)**

A lightweight, telemetry-free **WinUI 3 + Elevated LocalSystem Service** control center for **HP Victus / OMEN** laptops (`SSID: 8BBE`, `Roaree` platform and compatible HP ACPI-WMI systems). Built to replace **OMEN Gaming Hub** cleanly after uninstallation while retaining full hardware fan, power, GPU MUX, keyboard lighting, and battery charge-limit control.

---

## Screenshots

| System Vitals | Performance Control |
| :---: | :---: |
| ![System Vitals](./Screenshots/vitals.png) | ![Performance Control](./Screenshots/performance.png) |
| **Graphics Switcher** | **Keyboard Lighting** |
| ![Graphics Switcher](./Screenshots/graphs.png) | ![Keyboard Lighting](./Screenshots/lighting.png) |
| **Charging Control** | **Settings** |
| ![Charging Control](./Screenshots/charging.png) | ![Settings](./Screenshots/settings.png) |

---

## Key Features

- **System Vitals**:
  - Real-time CPU/GPU temperature (°C / °F), CPU/RAM utilization, storage drive health & temperatures.
  - Collapsible **60-second live telemetry line graphs** (CPU/GPU temps, utilization, fan RPMs, battery charge/discharge wattage).
  - Dedicated expandable **CPU Per-Core Temperatures** grid with stable scroll memory.
  - Dedicated expandable **GPU & iGPU Details Card** (NVIDIA discrete GPU and Intel Iris Xe / AMD Radeon integrated GPU stats, active power state, VRAM clocks/memory, PCIe generation & lanes, and throttle reasons).
  - Top resource-consuming processes with live discrete GPU engine activity tracking.
  - Session min / avg / max temperature & power metrics tracker.

- **Performance Control**:
  - Switch HP BIOS power/thermal policies (`Eco`, `Balanced`, `Performance`, and **`Quiet`** mode) synced with Windows 11 Power Modes (`powrprof.dll`).
  - **CPU Power & Thermal Limits (PL1 / PL2 & TCC Offset)**: Direct MSR tuning via kernel driver interface with seamless Windows Power Plan / PPM fallback when undervolt protection is active.
  - **NVIDIA dGPU Clock & Power Tuning (NVML)**: Core clock offset, memory clock offset, and adjustable GPU power limit targeting.
  - **HP BIOS Hardware Switches**: Direct toggles for HP Adaptive Battery Optimizer (ABO), Fast Charge BIOS control, and Fan Always On AC/Battery behavior.
  - Thermal fan control (`Auto`, `Max`, `Manual` slider, and editable **Dynamic Fan Curve** referenced by CPU / GPU / IR sensor).
  - **Timed Fan Purge / Cooldown**: 60-second automatic maximum RPM purge for rapid temperature dissipation.
  - **IR Sensor Bypass**: Built-in workaround mode for laptops with detached/faulty lid hall-effect sensors.
  - **Quick Profiles & Custom Presets**: Save, load, and switch custom hardware tuning profiles with one click.
  - **Windows Key Lock (Game Mode)**: Low-level keyboard hook to prevent accidental Start menu interruptions during gaming.
  - **Auto Display Refresh Rate**: Dynamically switches display refresh rate (e.g., 144Hz on AC power vs. 60Hz on Battery).

- **Graphics Switcher**: Read and switch GPU MUX state (`Hybrid` / `Discrete`) via HP BIOS WMI (`0x00001` / `0x00002` `0x52`), including Advanced Optimus detection.

- **Lighting**:
  - Native Windows 11 Dynamic Lighting (`LampArray` + optional `OMENLighting` VHF driver installer).
  - 4-Zone BIOS WMI fallback (`0x20009`) with reactive modes (Static, Breathing, Color Cycle, CPU/GPU Temp Reactive, Battery Level Reactive).
  - Separate AC vs. Battery brightness controls, low-battery auto-off backlight, and idle auto-off backlight timeout.
  - Optional NTFS hardlink launcher for **OMEN Light Studio** via Settings.

- **Charge Control** *(Integrated HP Charge Limiter)*:
  - Hysteresis charge threshold engine (`Stop` / `Start`, presets `60%` / `80%` / `90%`) using HP BIOS WMI `hpqBIntM` (`0x2B` GBCC/SBCC: `Auto 0x0000`, `Hold 0x0300`, `Inhibit 0x0500`).
  - **Smart Bypass**: Temporary `Until 100% Full`, `Charge 1 Hour`, or `Disable Bypass` without overwriting saved limits.
  - **Battery Calibration Workflow**: Semi-automated recalibration cycle for degraded battery fuel gauges.
  - **Battery Health & Wear Trend**: Historical canvas graph plotting estimated capacity loss over time.
  - **Thermal Guard**: Pauses charging above configurable battery temperature threshold, plus suspend/resume and shutdown `OffMode` / `OffMin` handling.
  - Live telemetry: Battery temp, health %, cycles (`BatteryCycleCount` / `GBTI 0x07` / `powercfg` estimate), voltage, power flow, remaining/full/design capacity, and authoritative **HP Adaptive Battery Optimizer** status (`root\hp\InstrumentedBIOS:HP_BIOSSetting`).
  - Built-in **Background Service Controls** (conflict detection against other repo maker @kralonur's `hp-charge-limit-rs`) and interactive **Debug & WMI Diagnostics Terminal** (`check`, `gbcc`, `gbti`, `abo`, `service`, `set auto|inhibit|hold`).

- **UX, Tray, Backup & Multi-Language Support**:
  - **Unified WinUI 3 Design**: Fully aligned typography, card hierarchy, and spacing across all views with custom OMEN red/orange accent gradients.
  - **Dark / Light / System** themes.
  - **7 Languages Supported**: Complete live runtime switching with 100% key and placeholder parity (598 synchronized keys across code and `.resw` files):
    - 🇺🇸 **English** (`en-US`)
    - 🇹🇷 **Türkçe** (`tr-TR`)
    - 🇮🇳 **हिन्दी** (`hi-IN`)
    - 🇫🇷 **Français** (`fr-FR`)
    - 🇩🇪 **Deutsch** (`de-DE`)
    - 🇪🇸 **Español** (`es-ES`)
    - 🇷🇺 **Русский** (`ru-RU`)
  - **System Tray Integration**: Native tray icon displaying live CPU/GPU temps, fan RPM, and battery level in tooltip; right-click context menu for quick power modes, fan purge, charge bypass, and game mode lock.
  - **Config Backup & Restore**: Export and import complete application settings, custom fan curves, power limits, lighting, and charge configurations to JSON.
  - **System Notifications & Alerts**: Configurable toast alerts for high CPU temp, high GPU temp, high battery temp, and low battery levels.

---

## Architecture

| Component | Target | Purpose |
| :--- | :--- | :--- |
| `VictusControlCenter.Contracts` | `net11.0-windows10.0.19041.0` | Shared enums, IPC DTOs (`IpcContracts`), GPU helpers, and bundled JSON profile loader (`OmenDataLoader`). |
| `VictusControlCenter.Service` | `net11.0-windows10.0.19041.0` | Elevated `LocalSystem` Windows Service (`VictusControlCenterService`) owning serialized access to `root\wmi:hpqBIntM` (`0x20008`, `0x20009`, `0x01`/`0x02`, `0x2B`, `0x07`), thermal loop, NVML GPU tuning, CPU power limit adjustments, and `ChargeControlManager`. Exposes Named Pipe `\\.\pipe\OmenControlService_IPC`. |
| `VictusControlCenter.App` | `net11.0-windows10.0.19041.0` | Packaged WinUI 3 desktop client (`runFullTrust`) using Windows App SDK 1.6 with Mica backdrop and system tray service. |

---

## Build & Installation

### Prerequisites
- Windows 10/11 (x64), version `10.0.19041.0` or newer
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- Visual Studio 2022+ (or MSBuild Build Tools) with **Windows App SDK 1.6** & **Windows SDK `10.0.26100.0`**

### 1. Build (`Release | x64`)
```powershell
dotnet restore VictusControlCenter.sln
dotnet build VictusControlCenter.sln -c Release -p:Platform=x64
```

### 2. Install Service + Certificate + MSIX (Administrator PowerShell)
Enable **Developer Mode** or **Sideload apps** in *Windows Settings -> System -> For developers*, then run:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\Scripts\Install-All.ps1 -InstallLightingDriver
```

> **Note for `Victus-Charge-Limiter` / `hp-charge-limit-rs` users:** `VictusControlCenterService` natively handles `0x2B` charge limiting and automatically migrates settings from `%ProgramData%\hp-charge-limit-rs\config.json` if found. Stop and disable `hp-charge-limit-rs` so only one service writes to BIOS WMI:
> ```powershell
> Stop-Service hp-charge-limit-rs -Force -ErrorAction SilentlyContinue
> Set-Service hp-charge-limit-rs -StartupType Disabled -ErrorAction SilentlyContinue
> ```

Individual helper scripts under `Scripts\`:
- `.\Scripts\Install-OmenControlService.ps1 -Configuration Release` — installs/updates `VictusControlCenterService`.
- `.\Scripts\Install-OmenLightingDriver.ps1 -LightingDevice 0` — optional `OMENLighting` VHF driver setup.
- `.\Scripts\Uninstall-OmenControlService.ps1` — removes service (add `-RemoveProgramData` to remove `%ProgramData%\VictusControlCenter`).

---

## License & Disclaimer

Licensed under the **[PolyForm Noncommercial License 1.0.0](./LICENSE)** (`PolyForm-Noncommercial-1.0.0`).
- **Permitted:** Personal, educational, research, modification, and non-commercial redistribution with attribution and notices preserved.
- **Not Permitted:** Any commercial use, bundling in commercial products, or commercial distribution without prior written permission.

*HP, OMEN, OMEN Gaming Hub, and VICTUS are trademarks of HP Inc. This project is an unofficial community tool with no affiliation to HP Inc.*

---

<a id="türkçe--victus-control-center"></a>
## Türkçe — VICTUS Control Center

**HP Victus / OMEN** dizüstü bilgisayarlar (`SSID: 8BBE`, `Roaree` platformu ve uyumlu HP ACPI-WMI sistemleri) için geliştirilmiş; **OMEN Gaming Hub** kaldırıldıktan sonra bile tüm donanım kontrollerini telemetrisiz ve bağımsız sürdüren **WinUI 3 + Yetkili LocalSystem Servisi** kontrol merkezidir.

> **Ekran Görüntüleri:** Sistem Değerleri, Performans Kontrolü, Grafik Değiştirici, Klavye Aydınlatması, Şarj Kontrol ve Ayarlar sekmelerine ait uygulama görselleri için yukarıdaki [Screenshots](#screenshots) galerisine göz atabilirsiniz ([`screenshots/`](./screenshots)).

### Öne Çıkan Özellikler

- **Sistem Değerleri (`System Vitals`)**:
  - Gerçek zamanlı CPU/GPU sıcaklıkları (°C / °F), CPU/RAM kullanımı, disk sağlık durumu ve sıcaklıkları.
  - Açılıp kapanabilir **60 saniyelik canlı telemetri grafiği** (CPU/GPU sıcaklıkları, fan devirleri, pil şarj/deşarj gücü).
  - Sayfa kaydırma konumunu koruyan **CPU Çekirdek Sıcaklıkları** detay paneli.
  - Ayrıntılı **GPU ve iGPU Bilgi Kartı** (NVIDIA harici kart ve Intel Iris Xe / AMD dahili grafik durumu, VRAM saatleri, PCIe hatları ve kısılma/throttle nedenleri).
  - En çok kaynak tüketen işlemler ve dGPU etkinlik takibi; oturum içi minimum / ortalama / maksimum değer kaydı.

- **Performans Kontrolü (`Performance Control`)**:
  - HP BIOS güç/termal modları (`Eco`, `Dengeli`, `Performans` ve **`Sessiz` / `Quiet`**) ve Windows 11 güç modu senkronizasyonu.
  - **CPU Güç ve Sıcaklık Sınırları (PL1 / PL2 & TCC Offset)**: MSR ve Windows PPM tabanlı güç/sıcaklık tavanı ayarı.
  - **NVIDIA dGPU Saat ve Güç Ayarı (NVML)**: Çekirdek/bellek frekans ofseti ve güç limiti yönetimi.
  - **HP BIOS Donanım Anahtarları**: HP Adaptive Battery Optimizer (ABO), Hızlı Şarj ve Prizde Fan Sürekli Açık seçeneklerini doğrudan yönetme.
  - Manuel fan kaydırıcısı, özelleştirilebilir **Dinamik Fan Eğrisi** ve tek tıkla 60 saniyelik **Maksimum Fan Tahliyesi (Fan Purge)**.
  - **IR Sensör Bypass**: Hall-effect sensörü arızalı veya kapağı açık algılanan cihazlar için performans koruma modu.
  - **Windows Tuşu Kilidi (Oyun Modu)** ve **Otomatik Ekran Yenileme Hızı (Priz/Pil Hz Değişimi)**.
  - Özel donanım profillerini kaydetme ve hızlıca geçiş yapma.

- **Grafik Değiştirici (`Graphics Switcher`)**: BIOS WMI üzerinden GPU MUX (`Hybrid` / `Discrete`) geçişi ve Advanced Optimus durumu.

- **Aydınlatma (`Lighting`)**:
  - Windows Dinamik Aydınlatma (`LampArray` + isteğe bağlı `OMENLighting` sürücüsü).
  - 4 bölgeli BIOS WMI yedeği (`0x20009`), sıcaklık/pil duyarlı dinamik efektler.
  - Priz ve pil için bağımsız parlaklık, düşük pilde otomatik kapatma ve boşta kalma zaman aşımı.
  - OMEN Light Studio NTFS hardlink entegrasyonu.

- **Şarj Kontrol (`Charge Control`)**:
  - HP BIOS WMI `0x2B` (GBCC/SBCC) üzerinden histerezisli şarj eşikleri (`%60`, `%80`, `%90` veya özel üst/alt sınır).
  - **Akıllı Geçici Bypass**: `%100 Dolana Kadar` veya `1 Saatlik Şarj` seçenekleri.
  - **Batarya Kalibrasyonu**: Pil göstergesini sıfırlayan yarı otomatik döngü.
  - **Aşınma ve Sağlık Eğilimi Grafiği**: Pil kapasite kaybını takip eden geçmiş grafiği.
  - **Termal Koruma**, uyku ve kapanış yönetimi, canlı voltaj, güç akışı ve Adaptive Battery Optimizer durumu.
  - Entegre WMI teşhis ve servis terminali.

- **Arayüz, Sistem Tepsisi ve 7 Dil Desteği**:
  - Tüm sekmelerde tutarlı WinUI 3 kart, başlık ve tipografi düzeni.
  - Canlı **7 Dil Desteği** (tam anahtar ve biçimlendirici uyumuyla): Türkçe, İngilizce, Hintçe, Fransızca, Almanca, İspanyolca ve Rusça.
  - CPU/GPU sıcaklıkları ve fan devrini gösteren gelişmiş **Sistem Tepsisi Simgesi** ve sağ tık hızlı menüsü.
  - Tüm ayarları tek tıkla JSON olarak dışa/içe aktaran **Yedekleme ve Geri Yükleme**.
  - Özelleştirilebilir yüksek sıcaklık ve düşük pil Windows bildirimleri.

### Kurulum (Yönetici PowerShell)
```powershell
dotnet restore VictusControlCenter.sln
dotnet build VictusControlCenter.sln -c Release -p:Platform=x64

Set-ExecutionPolicy -Scope Process Bypass
.\Scripts\Install-All.ps1 -InstallLightingDriver
```

### Lisans
Bu proje **[PolyForm Noncommercial License 1.0.0](./LICENSE)** altında yalnızca **ticari olmayan** kişisel, akademik ve topluluk amaçlı kullanımlar için lisanslanmıştır; ticari kullanımı yasaktır.
