# agent-bridge

Aplikasi kecil di tray (Windows) / menu bar (macOS) untuk tim PT Pejuang Teknologi Digital.
Tugasnya satu: **menyambungkan agen coding ke HP**. Saat agen minta izin, bertanya
(`AskUserQuestion`), atau minta persetujuan rencana (`ExitPlanMode`), kartunya muncul di HP dan
jawaban dari HP dikirim balik ke agen. Kalau HP tidak menjawab, agen kembali ke prompt terminal
seperti biasa.

Agen yang didukung:

| Agen | Yang bisa dari HP | Berkas yang diubah saat **Hubungkan** |
|---|---|---|
| Claude Code | izin, pertanyaan, rencana, kabar selesai, balas agen yang selesai (opsional) | `settings.json` di `~/.claude` dan `~/.claude-*` |
| Codex CLI | izin, kabar selesai | `~/.codex/hooks.json` (atau `$CODEX_HOME`). Setelah dihubungkan, buka `/hooks` di Codex sekali untuk mempercayai hook-nya. |
| Gemini CLI | pantau sesi dan kabar selesai (Gemini tidak punya event izin yang bisa dijawab) | `~/.gemini/settings.json` |
| Claude Code / Codex di WSL | sama seperti di atas | `~/.claude/settings.json`, `~/.codex/hooks.json` di distro |
| Claude Code / Codex lewat SSH | sama seperti di atas | digabung manual dari skrip yang dibuat aplikasi |

Tidak ada fitur lain: tanpa dock, media, berkas, atau notifikasi HP. Di Windows ada island kecil
khusus agen (lihat *Windows (island)*); di macOS hanya menu bar.

Turunan dari [Tepi](https://github.com/odlaver/tepi) (MIT, © R. Revaldo Vabiansyah): protokol HP,
relay, dan aturan hook diporting dari sana. Lihat `LICENSE` dan `NOTICE`.

## Pasang (3 langkah)

Build tim (dari Releases repo privat) sudah berisi alamat relay dan kode tim. Tidak ada yang perlu diisi.

### macOS

> Belum ada build Mac di Actions? Bangun langsung di Mac tim: pasang Go dan `xcode-select --install`, lalu
> `cd desktop && ./build-mac.sh` (minta alamat relay dan kode tim, hasilnya di `desktop/dist/`). Kode tim ikut
> tertanam: jangan bagikan hasilnya ke luar tim.

1. Unduh `agent-bridge-macos-universal.dmg` (Apple Silicon dan Intel), buka, seret **AgentBridge** ke
   **Applications**, lalu Eject disk image-nya.
2. Buka AgentBridge dari Applications. Aplikasi belum ditandatangani Apple (hanya tanda tangan ad-hoc),
   jadi pertama kali: **klik kanan › Buka › Buka**. Kalau macOS menolak, buka **Pengaturan Sistem ›
   Privasi & Keamanan**, klik **Tetap Buka**, masukkan kata sandi. Cukup sekali. (Alternatif Terminal:
   `xattr -dr com.apple.quarantine /Applications/AgentBridge.app`.) Petunjuk yang sama ada di
   `CARA BUKA.txt` di dalam disk image.
3. Browser membuka halaman **Mulai** dengan QR. Pindai dari aplikasi HP, lalu klik **Hubungkan semua**.

Selesai. Ikon ada di menu bar (tidak di Dock). Kalau dibuka langsung dari disk image atau Downloads,
halaman meminta pindah ke Applications dulu (hook agen menyimpan lokasi aplikasi).

### Windows (island)

Di Windows aplikasinya **AgentBridge.exe** (folder `windows/`): island kecil di tengah atas layar
ala Tepi, hanya bagian agen. Satu berkas exe, tanpa installer, butuh .NET Framework 4.8 (sudah ada
di Windows 10/11).

1. Unduh `AgentBridge.exe` dari Releases, jalankan. SmartScreen bisa memperingatkan karena exe
   belum ditandatangani: **More info › Run anyway**. Saat pertama jalan exe menyalin dirinya ke
   `%LOCALAPPDATA%\Programs\AgentBridge\`, menambah pintasan di Start menu, lalu jalan dari sana
   (lokasi tetap untuk hook agen dan autostart). Taruh `portable.txt` di sebelah exe kalau tidak mau.
2. Island langsung menampilkan QR: **Pindai dengan app Agent Bridge di HP**.
3. Setelah HP tersambung, island menampilkan agen yang ditemukan (Claude Code, Codex, Gemini).
   Klik **Hubungkan semua** (berkas agen dicadangkan dulu). Selesai.

- Kartu izin muncul di island dan di HP: **Izinkan**, **Tolak**, **Selalu** (sesi ini), **Sejenis
  10 mnt**, **Terminal**. Pertanyaan (`AskUserQuestion`) dan rencana (`ExitPlanMode`) juga bisa
  dijawab di island. Klik island untuk melihat sesi agen dan antrean perintah dari HP (× membatalkan).
- Menyala sendiri setelah restart (`HKCU\...\Run\AgentBridge`, bawaan nyala) dan langsung diam di
  island + tray, tanpa membuka jendela. Relay tersambung ulang sendiri setelah tidur/bangun atau
  ganti jaringan.
- Tray › **Pasangkan HP** mengulang langkah 2–3. Tray › **Pengaturan**: agen (Hubungkan/Lepas,
  WSL, skrip SSH), HP, dan **Lanjutan** (relay, kode tim, Wi-Fi yang sama, balas dari HP, antrean,
  mulai bersama Windows, bahasa, tema).
- Exe ini dan build Go Windows memakai folder data, `config.json`, mutex, dan penanda hook yang sama
  (`X-Bridge-Token`, `--ab-relay`), jadi bisa saling ganti; hanya satu yang jalan. Tepi asli boleh
  jalan bersamaan (nama, folder `%APPDATA%\Tepi`, port, dan hook-nya berbeda), tapi jangan
  hubungkan keduanya ke agen yang sama.
- Build Go untuk Windows (`agent-bridge-windows-go-*.zip`) sekarang sekunder: hanya artefak Actions,
  tidak masuk Release.

### Setelah itu

- **Menyala sendiri**: saat pertama jalan aplikasi mendaftar *mulai saat login* (macOS: LaunchAgent
  `~/Library/LaunchAgents/id.pejuangteknologi.agentbridge.plist` dengan `RunAtLoad` dan `KeepAlive`
  saat crash; Windows: `HKCU\...\Run`). Setelah komputer dinyalakan ulang aplikasi jalan diam di menu
  bar/tray tanpa membuka jendela. Matikan lewat menu › **Mulai saat login**. **Keluar** dari menu
  tidak membuat aplikasi dinyalakan lagi sampai login berikutnya.
- **Tidur/bangun dan ganti jaringan**: sambungan relay dibuka ulang otomatis begitu komputer bangun
  atau alamat jaringan berubah; kalau gagal, dicoba lagi dengan jeda 2 detik naik sampai 60 detik.
- HP yang sudah dipasangkan tidak perlu dipasangkan lagi setelah restart.
- Kalau aplikasi dipindah folder setelah agen dihubungkan: **Lanjutan › Agen**, **Lepas** lalu
  **Hubungkan** lagi (hook Codex/Gemini menyimpan lokasi aplikasi).

Build tanpa kode tim (build lokal, PR): halaman **Lanjutan › Koneksi** meminta alamat relay dan kode
tim, atau pakai **Juga lewat Wi-Fi yang sama** saja.

## Memasangkan HP

- Selama belum ada HP, halaman **Mulai** langsung menampilkan QR (kode 12 karakter di bawahnya untuk
  diketik). Kode berlaku 5 menit lalu diganti otomatis; hangus setelah 5 kali salah.
- Pasangkan ulang atau **Lupakan** HP: menu › **Pasangkan HP**, atau **Lanjutan › HP**.
- Build tim memakai **relay saja**: laptop tidak membuka port di jaringan (tidak ada dialog firewall)
  dan QR hanya berisi kode + alamat relay. **Lanjutan › Koneksi › Juga lewat Wi-Fi yang sama**
  membuka port LAN (sistem bisa minta izin firewall / Local Network sekali); pasangkan ulang HP
  sesudahnya supaya alamat Wi-Fi ikut di QR. Build tanpa kode tim memakai Wi-Fi secara bawaan.

Halaman itu hanya ada di `127.0.0.1` dan butuh kunci acak di URL yang dibuat setiap kali aplikasi jalan.

## Aplikasi HP (Android)

**Agent Bridge** (`id.pejuang.agentbridge`, folder `android/`, turunan Tepi Android, MIT).

1. Unduh `agent-bridge-<versi>.apk` dari Releases (atau artifact `agent-bridge-apk` di Actions) dan
   pasang. Android 8 ke atas.
2. Buka: aplikasi minta tiga izin satu per satu (notifikasi, tampil di atas aplikasi lain, jalan di
   latar), masing-masing boleh **Lewati**. Lalu kamera pemindai langsung terbuka: pindai QR di laptop.
3. Muncul **Tersambung ✓**. Selesai. Kartu muncul di atas layar saat agen bertanya; saat HP terkunci,
   lewat notifikasi.

- Izinkan, rencana, balasan, dan perintah selalu minta sidik jari / PIN dulu. Tolak tidak.
- Sesi agen › **Kirim perintah**: perintah antre untuk Claude Code, dijalankan saat gilirannya selesai
  (maks 5, 30 menit), bisa dibatalkan.
- Jalan lagi sendiri setelah HP restart atau aplikasi diperbarui. Di Xiaomi/HyperOS, Oppo, Vivo,
  Huawei muncul sekali petunjuk **Mulai otomatis**.
- Semua setelan lain ada di **Lanjutan** (kartu layar, notifikasi selesai, izin, putuskan laptop).
- Izin: internet, status jaringan, notifikasi, layanan latar (`specialUse`), mulai saat boot,
  pengecualian baterai, biometrik, tampil di atas aplikasi lain. Tanpa akses notifikasi,
  aksesibilitas, kamera (pemindai Google Play services), atau penyimpanan.
- Tanpa Google Play services: **Ketik kode** (alamat relay atau ip:port + kode 12 karakter, atau tempel
  tautan `agentbridge://pair?...`).

## Menghubungkan agen

**Hubungkan semua** di halaman **Mulai** memasang hook ke semua agen yang ditemukan (Claude Code,
Codex CLI, Gemini CLI) yang belum terhubung. Per agen: menu tray › **Hubungkan/Lepas ...**, atau
**Lanjutan › Agen**. Hook hanya ditulis saat tombol diklik, tidak pernah otomatis.

- Sebelum berkas diubah pertama kali, salinannya disimpan dengan akhiran `.bak-agent-bridge`.
- Hook dan pengaturan lain di berkas itu tidak disentuh. Hook Tepi (`X-Tepi-Token`, `--relay`) juga
  tidak disentuh. **Jangan hubungkan Tepi dan agent-bridge ke agen yang sama sekaligus**: keduanya
  akan menjawab hook yang sama.
- Berlaku untuk sesi agen yang baru dibuka.
- Claude Code: `Stop`, `StopFailure`, `SessionEnd` memakai `curl` (di Windows lewat Git Bash yang
  memang dibutuhkan Claude Code); event lain memakai hook `http`.
- Codex dan Gemini memanggil `agent-bridge --ab-relay <agen>`, yang meneruskan event ke aplikasi.
  Kalau aplikasi tidak jalan, perintah itu diam dan agen jalan seperti biasa.

**WSL** (Windows): halaman pengaturan › *Agen di WSL* › **Cari distro** › **Pasang di WSL**. Hook
memanggil `agent-bridge.exe` lewat interop WSL; interop harus menyala.

**SSH**: halaman pengaturan › **Buat skrip**. Folder `ssh` di folder data berisi `.agent-bridge/`
(skrip `ab-relay.sh` + `ab-header` berisi token), `hooks/` untuk digabung di server, dan
`cara-pakai.txt`. Sambungkan dengan `ssh -R <port>:127.0.0.1:<port> user@server`. Buat skrip lagi
kalau port berubah.

## Menjawab dari HP

- **Izinkan / Tolak** untuk izin biasa. **Izinkan sejenis 10 menit**: alat dan pola yang sama di sesi
  yang sama lewat otomatis selama 10 menit (perintah berantai, redirect, atau berisiko tidak pernah).
- Permintaan berisiko (hapus massal, unduh lalu jalankan, menyentuh rahasia, push paksa) selalu
  butuh jawaban baru.
- Pertanyaan: pilihan asli tampil di HP; pilihan ganda digabung `, `; jawaban lain diketik.
- Rencana: setujui, atau kirim masukan (agen lanjut merencanakan).
- Tidak dijawab dalam 110 detik, atau **Jawab di terminal**: keputusan kembali ke terminal.
- **Balas agen yang selesai** (Claude Code, mati sampai dinyalakan di pengaturan): saat giliran
  selesai (≥ 20 detik) dan HP online, hook `Stop` menunggu balasan dari HP sampai 10 menit; teks
  balasan dikirim sebagai `{"decision":"block","reason":...}` sehingga Claude lanjut bekerja.
  Tidak ada yang diketik ke terminal.
- **Kirim perintah dari HP** (Claude Code, nyala bawaan; matikan di pengaturan "Terima perintah dari
  HP"): pilih sesi di HP, tulis perintah. Kalau agen sedang menunggu balasan, langsung terkirim.
  Kalau masih bekerja, masuk antrean sesi itu (maks 5, kedaluwarsa 30 menit, bisa dibatalkan dari
  HP) lalu dikirim satu per satu tiap kali agen berhenti, lewat hook `Stop` yang sama. Antrean hanya
  di memori: hilang kalau aplikasi ditutup. Codex dan Gemini belum bisa.

## Relay dan kode tim

Tanpa relay, HP dan laptop harus satu Wi-Fi. Dengan relay tim (folder `relay/`, jalankan di server
dengan Docker), HP bisa menyambung dari mana saja:

1. Admin menjalankan relay dengan `RELAY_TEAMS=pejuang:<kode-tim>` (kode 8–128 karakter) di balik HTTPS.
2. Admin mengisi secret repo GitHub `AB_RELAY_URL` (`https://relay.domain.com`) dan `AB_TEAM_CODE`.
   CI menanamkan keduanya ke aplikasi (`-ldflags -X`), jadi anggota tim tidak mengisi apa pun:
   relay langsung menyala. Build Windows "island" (`windows/`) memakai nama env yang sama.
3. Tanpa build tim: **Lanjutan › Koneksi**, centang **Sambung lewat relay tim**, isi alamat dan
   **kode tim**, **Simpan**, lalu pasangkan HP lagi. Di build tim kolom ini juga bisa diubah;
   mengosongkan kode tim kembali ke kode bawaan.

> **Penting:** kode tim yang ditanam bisa dibaca dari berkas aplikasi. Repo, artefak Actions, dan
> Releases harus **privat**, dan aplikasi hanya dibagikan ke anggota tim. Kalau bocor, ganti kode di
> `RELAY_TEAMS` server dan secret `AB_TEAM_CODE`, lalu buat rilis baru.

Laptop membuka WebSocket keluar ke `<relay>/link?id=<id>` dengan header `X-Tepi-Link` (rahasia
laptop) dan `X-Relay-Team` (kode tim). Relay menolak laptop tanpa kode tim yang sah. Kalau
**Juga lewat Wi-Fi yang sama** menyala, HP di Wi-Fi yang sama memakai jalur langsung. Rincian format: [docs/protocol.md](docs/protocol.md).

## Keamanan

- Isi antara HP dan laptop disegel AES-256-CBC + HMAC-SHA256 dengan kunci pasangan (PBKDF2 dari
  kode). Relay hanya meneruskan isi tersegel; pemilik relay tidak bisa membaca atau memalsukannya.
  Setiap request bertanda waktu (±60 detik) dan nonce sekali pakai.
- Server hook hanya di `127.0.0.1`, butuh token acak (`X-Bridge-Token`), dan menolak request
  dari browser (header `Origin`).
- Halaman pengaturan hanya di `127.0.0.1`, memeriksa Host, dan butuh kunci sesi acak.
- Port LAN untuk HP (hanya kalau Wi-Fi dinyalakan; build tim mematikannya) terbuka di semua
  antarmuka, tetapi hanya menjawab request yang ditandatangani kunci pasangan (atau kode pemasangan
  yang masih berlaku).
- Tidak ada yang dijalankan dari HP. Jawaban HP hanya menjadi keluaran hook.
- Rahasia (kunci pasangan HP, rahasia relay, kode tim):
  - Windows: dilindungi DPAPI (akun Windows saat ini) di `%APPDATA%\agent-bridge\`.
  - macOS: berkas mode `0600` di folder `0700` `~/Library/Application Support/agent-bridge/`
    (tanpa Keychain supaya build tetap ringan). Siapa pun yang bisa masuk sebagai akun itu bisa
    membacanya, sama seperti berkas konfigurasi agen.
- Pengaturan biasa (port, token hook, alamat relay) ada di `config.json` di folder yang sama. Token
  hook memang juga tertulis polos di berkas hook agen.

## Build

```
cd desktop
go test ./...
# Windows (tanpa CGO)
set CGO_ENABLED=0
go build -trimpath -ldflags "-H=windowsgui -s -w" -o agent-bridge.exe ./cmd/agent-bridge
# macOS (systray butuh CGO)
CGO_ENABLED=1 go build -trimpath -ldflags "-s -w" -o agent-bridge ./cmd/agent-bridge
# Build tim: tambahkan ke -ldflags
#   -X 'agentbridge/internal/config.BakedRelayURL=$AB_RELAY_URL' -X 'agentbridge/internal/config.BakedTeamCode=$AB_TEAM_CODE'
```

Windows island (C#, compiler bawaan Windows, tanpa Visual Studio):

```
cd windows
build.cmd            :: hasil: build\AgentBridge.exe (set AB_RELAY_URL / AB_TEAM_CODE dulu untuk build tim)
tests\run.cmd        :: harness tanpa jendela, folder sementara
```

GitHub Actions (`.github/workflows/build.yml`) membuat `AgentBridge.exe` (island, utama untuk
Windows), zip Go Windows amd64/arm64 (sekunder, hanya artefak), serta
`AgentBridge.app` universal untuk macOS dalam `.dmg` (seret ke Applications) dan `.zip`; tag `v*`
membuat Release. Secret `AB_RELAY_URL` / `AB_TEAM_CODE` dipakai hanya lewat env build dan tidak
pernah dicetak; di PR dari fork secret kosong, jadi hasilnya build tanpa kode tim. Build macOS
hanya bertanda tangan ad-hoc (tanpa Developer ID/notarisasi), Windows tidak ditandatangani.

Struktur: `desktop/` aplikasi Go, `relay/` server relay tim (Node), `docs/protocol.md` protokol
untuk aplikasi Android di `android/`. APK: `.github/workflows/android.yml` (manual atau tag `v*`),
ditandatangani kunci tim dari secret `AB_KEYSTORE_BASE64`, `AB_STORE_PASSWORD`, `AB_KEY_ALIAS`,
`AB_KEY_PASSWORD`; tanpa secret memakai kunci debug CI (nama berkas `-debugkey`). Jangan build
Gradle di PC lemah, cukup CI.
