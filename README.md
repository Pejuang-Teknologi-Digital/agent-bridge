# Agent Bridge

Dikembangkan oleh PT Pejuang Teknologi Digital — https://pejuangteknologi.id/

Jembatan ringan antara **agen coding** di komputer dan **HP**-mu. Saat agen minta izin, bertanya
(`AskUserQuestion`), atau minta persetujuan rencana (`ExitPlanMode`), kartunya muncul di HP (dan di
island Windows); jawabanmu dikirim balik ke agen. Kalau HP tidak menjawab, agen kembali ke prompt
terminal seperti biasa. Dari HP kamu juga bisa membaca percakapan sesi, membalas agen yang selesai,
dan mengantrekan perintah berikutnya.

Diadaptasi dari [Tepi](https://github.com/odlaver/tepi) (MIT, © R. Revaldo Vabiansyah): protokol HP,
relay, dan aturan hook diporting dari sana, hanya bagian agen. Lihat `LICENSE` dan `NOTICE`.

| Agen | Yang bisa dari HP | Berkas yang diubah saat **Hubungkan** |
|---|---|---|
| Claude Code | izin, pertanyaan, rencana, kabar selesai, balas agen yang selesai, antrean perintah, percakapan, pemakaian token/kuota | `settings.json` di `~/.claude` dan `~/.claude-*` |
| Codex CLI | izin, kabar selesai | `~/.codex/hooks.json` (atau `$CODEX_HOME`). Setelah dihubungkan, buka `/hooks` di Codex sekali untuk mempercayai hook-nya. |
| Gemini CLI | pantau sesi dan kabar selesai (Gemini tidak punya event izin yang bisa dijawab) | `~/.gemini/settings.json` |
| Claude Code / Codex di WSL | sama seperti di atas | `~/.claude/settings.json`, `~/.codex/hooks.json` di distro |
| Claude Code / Codex lewat SSH | sama seperti di atas | digabung manual dari skrip yang dibuat aplikasi |

Bagian-bagiannya:

- `windows/` — **AgentBridge.exe**, aplikasi utama Windows: island kecil di tengah atas layar + ikon tray.
- `desktop/` — aplikasi Go: menu bar macOS (dan alternatif tray untuk Windows).
- `android/` — aplikasi HP **Agent Bridge** (Android 8+).
- `relay/` — relay tim opsional (Node) supaya HP tersambung dari mana saja. Panduan: [`relay/README.md`](relay/README.md).
- `docs/protocol.md` — protokol HP, relay, kode undangan, dan hook.

## Pasang

Unduh dari halaman **Releases** repo ini. Build publik tidak berisi alamat relay atau kode tim apa pun:
tanpa relay, HP dan komputer cukup satu Wi-Fi; dengan relay tim, tempel **kode undangan** sekali
(lihat *Gabung tim*).

### Windows (island) — disarankan

Satu berkas `AgentBridge.exe`, tanpa installer, butuh .NET Framework 4.8 (sudah ada di Windows 10/11).

1. Unduh `AgentBridge.exe`, jalankan. SmartScreen bisa memperingatkan karena exe belum
   ditandatangani: **More info › Run anyway**. Saat pertama jalan exe menyalin dirinya ke
   `%LOCALAPPDATA%\Programs\AgentBridge\`, menambah pintasan di Start menu, lalu jalan dari sana
   (lokasi tetap untuk hook agen dan autostart). Taruh berkas `portable.txt` di sebelah exe kalau tidak mau.
2. Island membuka panduan singkat: **Tempel kode undangan tim** (atau **Lewati (Wi-Fi saja)**), lalu QR
   untuk HP, lalu **Hubungkan semua** agen yang ditemukan. Selesai.

Island tetap kecil di tengah atas; klik untuk melihat sesi agen dan antrean. Tray › **Pengaturan**
berisi tiga halaman: **HP dan akun**, **Agen coding**, **Notifikasi**.

### macOS

1. Unduh `agent-bridge-macos-universal.dmg` (Apple Silicon dan Intel), buka, seret **AgentBridge** ke
   **Applications**, lalu Eject disk image-nya.
2. Aplikasi belum dinotarisasi Apple (hanya tanda tangan ad-hoc), jadi pertama kali buka dari
   Applications dengan **klik kanan › Buka › Buka**. Kalau macOS tetap menolak: **Pengaturan Sistem ›
   Privasi & Keamanan › Tetap Buka**, masukkan kata sandi. Cukup sekali. (Alternatif Terminal:
   `xattr -dr com.apple.quarantine /Applications/AgentBridge.app`.) Petunjuk yang sama ada di
   `CARA BUKA.txt` di dalam disk image.
3. Browser membuka halaman **Mulai**: tempel kode undangan tim (atau **Lewati (Wi-Fi saja)**), pindai
   QR dari HP, lalu **Hubungkan semua**.

Ikon ada di menu bar (tidak di Dock). Kalau dibuka langsung dari disk image atau Downloads, halaman
meminta pindah ke Applications dulu (hook agen menyimpan lokasi aplikasi).

### Windows (build Go, alternatif)

Kalau tidak ingin island: build Go memakai ikon tray dan halaman pengaturan di jendela Edge/Chrome.
Zip `agent-bridge-windows-go-amd64.zip` / `-arm64.zip` ada di artefak GitHub Actions (tidak di Release),
atau bangun sendiri (lihat *Build dari sumber*). Exe ini dan island memakai folder data, `config.json`,
mutex, dan penanda hook yang sama, jadi bisa saling ganti; hanya satu yang jalan.

## Gabung tim (kode undangan)

Relay tim membuat HP bisa menjangkau komputer dari mana saja (data seluler, Wi-Fi lain). Admin tim
menjalankan relay ([`relay/README.md`](relay/README.md)) lalu membagikan **satu kode undangan**
`ab1-…` yang berisi alamat relay dan kode tim.

- **Pertama kali**: tempel di langkah pertama island / halaman **Mulai**, klik **Gabung**.
- **Kapan saja**: **Pengaturan › HP dan akun › Kode undangan tim**, tempel, **Gabung** (atau Enter).
  Kode boleh ditempel bersama kalimat di sekitarnya (mis. pesan chat utuh). Kolom manual **Alamat
  relay** dan **Kode tim** tetap ada di bawahnya.
- **Lewat skrip** (aplikasi sedang tidak berjalan): `AgentBridge.exe --join ab1-…` (island) atau
  `agent-bridge join ab1-…` (build Go; di macOS
  `/Applications/AgentBridge.app/Contents/MacOS/agent-bridge join ab1-…`). Mencetak hasil, exit 0/1.
  Di PowerShell tambahkan `| Write-Output` supaya menunggu dan menampilkan hasilnya.
- **Membuat kode** (admin, atau anggota yang ingin mengundang): setelah relay dan kode tim terisi,
  **HP dan akun › Koneksi › Buat kode undangan › Salin**.

Setelah bergabung, relay menyala dan aplikasi **tidak** membuka port Wi-Fi (tidak ada dialog firewall),
kecuali kamu sendiri menyalakan **Juga lewat Wi-Fi yang sama**. Pasangkan HP sesudah bergabung supaya
alamat relay ikut di QR.

> Kode undangan adalah rahasia: siapa pun yang memegangnya bisa memakai relay tim. Bagikan hanya ke
> anggota tim lewat jalur pribadi. Kalau bocor, admin mengganti kode tim di relay lalu membagikan kode
> undangan baru.

## Memasangkan HP

1. Unduh `agent-bridge-<versi>.apk` dari Releases (atau artefak `agent-bridge-apk` di Actions) dan pasang.
   APK tidak dari Play Store, jadi Android meminta izin **Instal aplikasi tidak dikenal** untuk browser /
   pengelola berkas. **Play Protect** bisa memperingatkan aplikasi yang belum dikenalnya: pilih
   **Detail lainnya › Tetap instal**. Alternatif dari komputer: `adb install agent-bridge-<versi>.apk`.
2. Buka aplikasinya: tiga izin diminta satu per satu (notifikasi, tampil di atas aplikasi lain, jalan di
   latar), masing-masing boleh **Lewati**. Lalu pemindai terbuka: pindai QR di komputer.
3. Muncul **Tersambung ✓**. Selesai.

- QR berganti tiap 5 menit selama belum ada HP; kode 12 karakter di bawahnya bisa diketik di HP
  (**Ketik kode**) kalau kamera/Google Play services tidak ada. Hangus setelah 5 kali salah.
- Pasangkan ulang atau **Lupakan** HP: tray › **Pasangkan HP**, atau **Pengaturan › HP dan akun**.
- Tanpa relay: HP harus di Wi-Fi yang sama dan sistem bisa meminta izin firewall / Local Network sekali.
- HP yang sudah dipasangkan tidak perlu dipasangkan lagi setelah restart.
- Aplikasi HP jalan lagi sendiri setelah HP restart. Di Xiaomi/HyperOS, Oppo, Vivo, Huawei muncul
  sekali petunjuk **Mulai otomatis**.

## Menghubungkan agen

**Hubungkan semua** (panduan pertama, atau **Pengaturan › Agen coding**) memasang hook ke semua agen
yang ditemukan dan belum terhubung. Per agen: **Hubungkan / Lepas**. Hook hanya ditulis saat tombol
diklik, tidak pernah otomatis.

- Sebelum berkas diubah pertama kali, salinannya disimpan dengan akhiran `.bak-agent-bridge`. Hook dan
  pengaturan lain di berkas itu tidak disentuh.
- Berlaku untuk sesi agen yang **baru** dibuka.
- Hook Tepi (`X-Tepi-Token`, `--relay`) tidak disentuh, tapi **jangan hubungkan Tepi dan Agent Bridge ke
  agen yang sama sekaligus**: keduanya menjawab hook yang sama (aplikasi memberi peringatan).
- Codex dan Gemini memanggil `AgentBridge.exe --ab-relay <agen>` / `agent-bridge --ab-relay <agen>`.
  Kalau aplikasi tidak jalan, perintah itu diam dan agen jalan seperti biasa.
- **WSL** (Windows): *Agen di WSL* › **Cari distro** › **Pasang di WSL** (interop WSL harus menyala).
- **SSH**: **Buat skrip** menghasilkan folder `ssh` di folder data (skrip `ab-relay.sh`, `hooks/` untuk
  digabung di server, `cara-pakai.txt`). Sambungkan dengan `ssh -R <port>:127.0.0.1:<port> user@server`.
- Aplikasi dipindah folder setelah agen dihubungkan: **Lepas** lalu **Hubungkan** lagi.

## Menjawab dari HP

- **Izinkan / Tolak**; **Selalu** (sesi ini); **Izinkan sejenis 10 menit**: alat dan pola yang sama di sesi
  yang sama lolos otomatis selama 10 menit (perintah berantai, redirect, atau berisiko tidak pernah).
- Permintaan berisiko (hapus massal, unduh lalu jalankan, menyentuh rahasia, push paksa) selalu ditanya lagi.
- Pertanyaan: pilihan asli tampil di HP; pilihan ganda digabung `, `; jawaban lain bisa diketik.
- Rencana: setujui, atau kirim masukan (agen lanjut merencanakan).
- Tidak dijawab dalam 110 detik, atau **Jawab di terminal**: keputusan kembali ke terminal.
- Izinkan, rencana, balasan, dan perintah di HP selalu minta sidik jari / PIN dulu. Tolak tidak.
- Di Windows kartu yang sama juga bisa dijawab langsung di island.
- **Claude menunggu HP setelah selesai** (nyala bawaan): saat giliran Claude Code selesai dan HP online,
  Claude menunggu balasanmu dari HP sampai 10 menit (island menampilkan *Menunggu HP · m:ss*). Mau
  mengetik sendiri di terminal? **Tekan Esc di terminal**. Matikan di **Agen coding › Tunggu balasan dari
  HP saat agen selesai** (macOS/Go: *Balas agen yang selesai dari HP*).
- **Perintah dari HP masuk kapan?** Saat Claude sedang bekerja: di langkah alat berikutnya (langsung
  masuk ke konteks Claude, tidak menunggu giliran selesai). Saat Claude menunggu HP: seketika. Saat
  Claude diam tanpa menunggu: bersama pesan berikutnya di terminal / saat giliran berikutnya selesai.

## Percakapan, balasan, dan antrean (Claude Code)

- **Percakapan**: halaman sesi di HP memuat isi percakapan dari transkrip sesi (hanya dibaca di
  komputer, dikirim tersegel). Matikan di **Agen coding › Tampilkan percakapan di HP**.
- **Balas agen yang selesai** (Windows: *Tunggu balasan dari HP saat agen selesai*; nyala bawaan): saat
  giliran selesai dan HP online, hook `Stop` menunggu balasan dari HP (bawaan 10 menit); teksnya dikirim
  ke Claude sebagai lanjutan pekerjaan. Tidak ada yang diketik ke terminal.
- **Kirim perintah dari HP** (nyala; Windows: *Antrean perintah dari HP*, macOS: *Terima perintah dari
  HP*): pilih sesi, tulis perintah. Kalau agen sedang bekerja, perintah masuk antrean sesi itu (maks 5,
  kedaluwarsa 30 menit, bisa dibatalkan) dan masuk di langkah alat berikutnya; tanpa langkah alat lagi,
  saat agen berhenti. Antrean hanya di memori.
- **Sesi yang sudah berjalan** sebelum aplikasi dibuka ikut muncul sebagai *diam* (**Temukan sesi Claude
  yang sudah berjalan**).
- Codex dan Gemini belum bisa membalas atau mengantre.

## Token dan kuota

Model, persentase konteks, biaya sesi, dan kuota paket (5 jam / 7 hari) diambil dari **status line**
Claude Code dan tampil di island, halaman pengaturan, dan HP.

- Status line dipasang saat **Hubungkan** Claude Code. Kalau Claude Code sudah dihubungkan dengan versi
  lama aplikasi, klik **Hubungkan** sekali lagi. Status line milikmu sendiri tetap jalan (dirangkai di
  belakang), dan dikembalikan saat **Lepas**.
- Angka muncul setelah sesi Claude Code berikutnya menggambar status line-nya.
- Kuota 5 jam / 7 hari (`rate_limits`) hanya dikirim Claude Code versi baru untuk langganan **Pro/Max**;
  dengan API key atau versi lama yang tampil hanya model, konteks, dan biaya.

## Menyala sendiri

- Saat pertama jalan aplikasi mendaftar *mulai saat login* (Windows: `HKCU\...\Run\AgentBridge`; macOS:
  LaunchAgent `~/Library/LaunchAgents/id.pejuangteknologi.agentbridge.plist`). Setelah restart aplikasi
  diam di island/tray/menu bar tanpa membuka jendela. Matikan lewat **Jalan saat Windows mulai** (Windows:
  **Pengaturan › Agen coding › Umum**) atau **Mulai saat login** (macOS/Go: menu atau footer halaman).
- **Keluar** dari menu tidak menyalakan aplikasi lagi sampai login berikutnya.
- Sambungan relay dibuka ulang otomatis setelah tidur/bangun atau ganti jaringan (jeda 2 detik naik
  sampai 60 detik).

## Keamanan

- **Tersegel ujung ke ujung**: isi antara HP dan komputer disegel AES-256-CBC + HMAC-SHA256 dengan kunci
  pasangan (PBKDF2 dari kode pemasangan). Relay hanya meneruskan isi tersegel: pemilik relay tidak bisa
  membaca atau memalsukannya. Setiap request bertanda waktu (±60 detik) dan nonce sekali pakai.
- **Kode tim menjaga relay**: relay hanya menerima laptop yang menunjukkan kode tim yang sah
  (`X-Relay-Team`). Kode tim tidak membuka HP atau sesi siapa pun; ia hanya izin memakai relay.
- **Kode undangan = rahasia**: berisi kode tim. Bagikan hanya ke anggota tim; ganti kode tim di relay
  kalau bocor.
- Server hook hanya di `127.0.0.1`, butuh token acak (`X-Bridge-Token`), dan menolak request dari
  browser. Halaman pengaturan (build Go) hanya di `127.0.0.1`, memeriksa Host, dan butuh kunci sesi acak.
- Port Wi-Fi untuk HP (hanya kalau dinyalakan, atau tanpa relay) hanya menjawab request yang
  ditandatangani kunci pasangan atau kode pemasangan yang masih berlaku.
- Tidak ada perintah yang dijalankan dari HP: jawaban HP hanya menjadi keluaran hook, dan perintah dari
  HP hanya diteruskan ke Claude Code sebagai teks.
- Rahasia (kunci pasangan HP, rahasia relay, kode tim): Windows memakai DPAPI (akun Windows saat ini) di
  `%APPDATA%\agent-bridge\`; macOS berkas mode `0600` di folder `0700`
  `~/Library/Application Support/agent-bridge/`. Pengaturan biasa (port, token hook, alamat relay) ada di
  `config.json` di folder yang sama.

## Build dari sumber

Windows island (C#, compiler bawaan Windows, tanpa Visual Studio):

```
cd windows
build.cmd            :: hasil: build\AgentBridge.exe
tests\run.cmd        :: harness tanpa jendela, folder sementara
```

Aplikasi Go (`desktop/`, Go sesuai `go.mod`):

```
cd desktop
go vet ./...
go test ./...
# Windows (tanpa CGO)
set CGO_ENABLED=0
go build -trimpath -ldflags "-H=windowsgui -s -w" -o agent-bridge.exe ./cmd/agent-bridge
# macOS: .app + .dmg universal (butuh Xcode Command Line Tools: xcode-select --install)
./build-mac.sh       # hasil di desktop/dist/
```

Android: lewat GitHub Actions (`.github/workflows/android.yml`, manual atau tag `v*`). Tanpa secret
penandatangan, APK memakai kunci debug CI (nama berkas `-debugkey`); untuk rilis sendiri isi
`AB_KEYSTORE_BASE64`, `AB_STORE_PASSWORD`, `AB_KEY_ALIAS`, `AB_KEY_PASSWORD`.

Relay: [`relay/README.md`](relay/README.md).

GitHub Actions (`.github/workflows/build.yml`) membangun dan menguji `AgentBridge.exe`, zip Go Windows,
dan `AgentBridge.app` macOS (`.dmg` + `.zip`); tag `v*` membuat Release. Build macOS hanya bertanda
tangan ad-hoc, exe Windows tidak ditandatangani.

Build privat opsional: env `AB_RELAY_URL` + `AB_TEAM_CODE` saat build menanam relay dan kode tim ke
binari; hasilnya berisi kode tim, jangan pernah dibagikan di luar tim.

## Lisensi

MIT, lihat [`LICENSE`](LICENSE). Diadaptasi dari [Tepi](https://github.com/odlaver/tepi) dan
[Tepi Android](https://github.com/odlaver/tepi-android) (MIT, © R. Revaldo Vabiansyah); rincian bagian
yang diporting dan modul pihak ketiga ada di [`NOTICE`](NOTICE).

Dikelola oleh PT Pejuang Teknologi Digital — https://pejuangteknologi.id/
