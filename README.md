# PharmacyPOS

Offline-first Philippine clinic and pharmacy point-of-sale system built with **.NET 10**, **SQLite (WAL)**, and a unified **Control Server + Browser POS** architecture (matching the OB-GYNE Control Server style).

Repository: <https://github.com/juarejunjoseph/pharmacy-pos-C>

## Solution layout

- `POS.Shared` — Domain models, unit conversions, and deterministic Philippine VAT/statutory discount calculator (`PosTaxCalculator`).
- `POS.Data` — SQLite schema initialization, safe WAL backups, append-only immutability triggers, FEFO batch inventory, checkout, auth, settings, and BIR reporting services.
- `POS.Hardware` — Cross-platform ESC/POS thermal receipt builder, Dot-Matrix ESC/P loose-leaf formatter, LAN TCP 9100 / Serial COM / File Debug / Windows Raw Spooler (`winspool.drv`, no Crystal Reports or print preview), and Windows queue voice announcer.
- `POS.WebApp` — ASP.NET Core 10 Minimal API + zero-npm responsive web UI (Cashier POS, Inventory & Batches, Queue Management, Customer Queue TV `/queue`, Reports & Audit, Settings & Users).
- `POS.WebHost` — Cross-platform CLI / **Docker** server host (runs on macOS, Linux, Windows).
- `POS.ServerApp` — **Windows Control Server** (WinForms + System Tray EXE) embedding `POS.WebApp`, displaying Local & LAN URLs, Start/Stop/Restart, Windows auto-start, live server log, and one-click database backup.
- `POS.CashierApp` — Lightweight Windows launcher that connects to the Control Server LAN URL.
- `tests/POS.Tests` — xUnit unit and integration tests.

## Core Mode vs. Hidden BIR RMO 24-2023 Mode

- **Core Mode (Default — `BirPosModeEnabled = false`):**
  - Thermal sales invoice printing is **locked/hidden** so the pharmacy does **not** accidentally issue unregistered thermal receipts before BIR PTU approval.
  - Cashiers run FEFO inventory, barcode checkout, PH Senior/PWD/Solo Parent/NAAC discount calculation, and queue tracking on-screen while handwriting their **manual BIR Sales Invoice booklet** (with an optional `Manual SI#` field to log the booklet number).
- **BIR POS Mode (Hidden under Admin Settings → Compliance / BIR RMO 24-2023):**
  - Only enable after receiving **BIR Software Accreditation & Final Permit to Use (PTU)**.
  - Unlocks non-resettable `SI-00000001` sequencing, accumulating Grand Total (GT) counter, X-Reading / Z-Reading, daily `.txt` e-Journal export, and RR 7-2024 compliant thermal `SALES INVOICE` printing (with MIN, Serial, PTU #, Accreditation #, and `REPRINT` watermark).

## Run on macOS / Linux / Windows using Docker

```bash
docker compose up --build
```

Then open **<http://localhost:5050>** in your browser (and **<http://localhost:5050/queue>** for the Customer Queue TV Board).

Data persists in the `pharmacy_pos_data` Docker volume (`/data/pharmacy-pos.db`).

## Install on Windows (Control Server `.exe` Installer)

Push to `main` (or create a release tag such as `v1.0.0`). GitHub Actions automatically:
1. Runs `dotnet build` and `dotnet test` + verifies the Docker image build.
2. Publishes a **self-contained `win-x64` Control Server** (no separate .NET runtime required).
3. Builds **`PharmacyPOS-Setup.exe`** (Inno Setup installer with optional Windows Firewall rule for TCP port `5050`) and a portable ZIP.
4. Uploads both to GitHub Actions artifacts (and attaches them to the GitHub Release on `v*` tags).

To create a release installer on GitHub:
```bash
git tag v1.0.0
git push origin v1.0.0
```

## Local Development (.NET 10 SDK)

```bash
dotnet restore PharmacyPOS.sln
dotnet build PharmacyPOS.sln --configuration Release --no-restore
dotnet test tests/POS.Tests/POS.Tests.csproj --configuration Release --no-build
```

Run the cross-platform web host locally:
```bash
dotnet run --project src/POS.WebHost/POS.WebHost.csproj
```
