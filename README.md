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

- **System Vitals**: Real-time CPU/GPU temperature (°C / °F), CPU/RAM utilization, storage health overview (loaded on startup to keep layout stable), active fan RPMs, and top resource processes.
- **Performance Control**:
  - Switch HP BIOS power/thermal policies (`Eco`, `Balanced`, `Performance`) synced with Windows 11 Power Modes (`powrprof.dll`).
  - Optional automation (`Auto Eco on Battery`, `Auto Performance on Game`, `Dynamic Power`).
  - Thermal fan control (`Auto`, `Max`, `Manual` slider, and editable **Dynamic Fan Curve** referenced by CPU / GPU / IR sensor).
- **Graphics Switcher**: Read and switch GPU MUX state (`Hybrid` / `Discrete`) via HP BIOS WMI (`0x00001` / `0x00002` `0x52`).
- **Lighting**: Native Windows 11 Dynamic Lighting (`LampArray` + optional `OMENLighting` VHF driver installer), 4-zone BIOS WMI fallback (`0x20009`), and an optional NTFS hardlink launcher for **OMEN Light Studio** (`Settings`).
- **Charge Control** *(Integrated HP Charge Limiter)*:
  - Hysteresis charge threshold engine (`Stop` / `Start`, presets `60%` / `80%` / `90%`) using HP BIOS WMI `hpqBIntM` (`0x2B` GBCC/SBCC: `Auto 0x0000`, `Hold 0x0300`, `Inhibit 0x0500`).
  - **Smart Bypass**: Temporary `Until 100% Full`, `Charge 1 Hour`, or `Disable Bypass` without overwriting saved limits.
  - **Thermal Guard**: Pauses charging above configurable battery temperature threshold, plus suspend/resume and shutdown `OffMode` / `OffMin` handling.
  - Live telemetry: Battery temp, health %, cycles (`BatteryCycleCount` / `GBTI 0x07` / `powercfg` estimate), voltage, power flow, remaining/full/design capacity, and authoritative **HP Adaptive Battery Optimizer** status (`root\hp\InstrumentedBIOS:HP_BIOSSetting`).
  - Built-in **Background Service Controls** (conflict detection against other repo maker @kralonur's `hp-charge-limit-rs`) and interactive **Debug & WMI Diagnostics Terminal** (`check`, `gbcc`, `gbti`, `abo`, `service`, `set auto|inhibit|hold`).
- **UX, Tray & Localization**:
  - **Dark / Light / System** themes matching HP Victus / OMEN gradient styling.
  - Full live switching between **English (`en-US`)** and **Turkish (`tr-TR`)** (`330` synchronized string keys).
  - Native Win32 **System Tray** icon (transparent monochrome V logo) with configurable **Show tray icon** and **Minimize to tray on exit**.

---

## Architecture

| Component | Target | Purpose |
| :--- | :--- | :--- |
| `VictusControlCenter.Contracts` | `net8.0-windows10.0.19041.0` | Shared enums, IPC DTOs (`IpcContracts`), and bundled JSON profile loader (`OmenDataLoader`). |
| `VictusControlCenter.Service` | `net8.0-windows10.0.19041.0` | Elevated `LocalSystem` Windows Service (`VictusControlCenterService`) owning serialized access to `root\wmi:hpqBIntM` (`0x20008`, `0x20009`, `0x01`/`0x02`, `0x2B`, `0x07`), thermal loop, and `ChargeControlManager`. Exposes Named Pipe `\\.\pipe\OmenControlService_IPC`. |
| `VictusControlCenter.App` | `net8.0-windows10.0.19041.0` | Packaged WinUI 3 desktop client (`runFullTrust`) using Windows App SDK 1.6. |

---

## Build & Installation

### Prerequisites
- Windows 10/11 (x64), version `10.0.19041.0` or newer
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- Visual Studio 2022+ (or MSBuild Build Tools) with **Windows App SDK 1.6** & **Windows SDK `10.0.26100.0`**

### 1. Generate a Local Code-Signing Certificate (First Clone Only)
MSIX signing certificates (`*.pfx` / `*.cer`) are excluded via `.gitignore`. Before building the MSIX package on a fresh clone, create or assign a self-signed certificate in `VictusControlCenter.App\` matching `<PackageCertificateKeyFile>VictusControlCenter_Dev.pfx</PackageCertificateKeyFile>` (or update `PackageCertificateKeyFile` in `VictusControlCenter.App.csproj`):

```powershell
# Example (Visual Studio -> Project -> Packaging -> Create Test Certificate, or PowerShell):
$cert = New-SelfSignedCertificate -Type Custom -Subject "CN=OmenControlCenterDev" `
  -KeyUsage DigitalSignature -FriendlyName "VICTUS Control Center Dev" `
  -CertStoreLocation "Cert:\CurrentUser\My" `
  -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
$pwd = ConvertTo-SecureString -String "ChangeMe123!" -Force -AsPlainText
Export-PfxCertificate -Cert $cert -FilePath ".\VictusControlCenter.App\VictusControlCenter_Dev.pfx" -Password $pwd
```

### 2. Build (`Release | x64`)
```powershell
dotnet restore VictusControlCenter.sln
& "C:\Program Files\Microsoft Visual Studio\18\Professional\MSBuild\Current\Bin\amd64\MSBuild.exe" VictusControlCenter.sln /t:Build /p:Configuration=Release /p:Platform=x64 /m:1 /v:minimal
```
*(Adjust the `MSBuild.exe` path for VS 2022 Enterprise/Community if needed.)*

### 3. Install Service + Certificate + MSIX (Administrator PowerShell)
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
- `.\Scripts\Install-OmenControlService.ps1 -Configuration Release` — installs/updates `VictusControlCenterService` (`-UseScheduledTask` fallback supported).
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

> **Ekran Görüntüleri:** Sistem Değerleri, Performans Kontrolü, Grafik Değiştirici, Klavye Aydınlatması ve Şarj Kontrol sekmelerine ait uygulama görselleri için yukarıdaki [Screenshots](#screenshots) galerisine göz atabilirsiniz ([`screenshots/`](./screenshots)).

### Öne Çıkan Özellikler
- **Sistem Değerleri (`System Vitals`)**: CPU/GPU sıcaklıkları (°C / °F), CPU/RAM kullanımı, açılışta güncellenen kararlı depolama durumu, fan devirleri ve en çok kaynak tüketen işlemler.
- **Performans Kontrolü (`Performance Control`)**: HP BIOS güç/termal modları (`Eco`, `Dengeli`, `Performans`), Windows 11 güç modu senkronizasyonu, otomatik pil/oyun profilleri, manuel fan kaydırıcısı ve özelleştirilebilir dinamik fan eğrisi.
- **Grafik Değiştirici (`Graphics Switcher`)**: BIOS WMI üzerinden GPU MUX (`Hybrid` / `Discrete`) geçişi.
- **Aydınlatma (`Lighting`)**: Windows Dinamik Aydınlatma (`LampArray` + isteğe bağlı `OMENLighting` sürücüsü), doğrudan 4 bölgeli BIOS WMI kontrolü (`0x20009`) ve Ayarlar üzerinden OMEN Light Studio NTFS hardlink desteği.
- **Şarj Kontrol (`Charge Control`)**:
  - HP BIOS WMI `0x2B` (GBCC/SBCC) üzerinden histerezisli şarj eşikleri (`%60`, `%80`, `%90` veya özel üst/alt sınır), **Geçici Bypass** (`%100 Dolana Kadar`, `1 Saat`), **Termal Koruma** ve uyku/kapanış modları.
  - Canlı pil sıcaklığı, sağlık %, döngü sayısı, voltaj, güç akışı ve doğrudan `HP_BIOSSetting` üzerinden **Adaptive Battery Optimizer** durumu.
  - En altta yerleşik **Windows Servis Yönetimi** (diğer repo sahibi @kralonur'un `hp-charge-limit-rs` çakışma kontrolü dahil) ve etkileşimli **Debug & WMI Tanılama Terminali**.
- **Tema, Sistem Tepsisi ve Dil**: Koyu / Açık tema, canlı **Türkçe / İngilizce** dil geçişi, pencereyi kapatınca tepsiye küçültme desteği ve Windows 11 uyumlu şeffaf siyah **V** sistem tepsisi simgesi.

### Kurulum (Yönetici PowerShell)
```powershell
# İsteğe bağlı olarak ilk klonda kendi dev sertifikanızı VictusControlCenter.App\VictusControlCenter_Dev.pfx olarak oluşturduktan sonra:
dotnet restore VictusControlCenter.sln
& "C:\Program Files\Microsoft Visual Studio\18\Professional\MSBuild\Current\Bin\amd64\MSBuild.exe" VictusControlCenter.sln /t:Build /p:Configuration=Release /p:Platform=x64 /m:1 /v:minimal

Set-ExecutionPolicy -Scope Process Bypass
.\Scripts\Install-All.ps1 -InstallLightingDriver
```

### Lisans
Bu proje **[PolyForm Noncommercial License 1.0.0](./LICENSE)** altında yalnızca **ticari olmayan** kişisel, akademik ve topluluk amaçlı kullanımlar için lisanslanmıştır; ticari kullanımı yasaktır.
