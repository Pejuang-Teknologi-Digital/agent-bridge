# Relay tim (self-host)

Relay kecil (Node, satu berkas `server.js`, turunan relay Tepi) supaya HP bisa menjangkau laptop dari
mana saja, tidak hanya di Wi-Fi yang sama. Laptop membuka WebSocket **keluar** ke relay; HP mengirim
request HTTPS ke relay, lalu relay meneruskannya lewat WebSocket itu.

Relay **tidak bisa membaca isi**: badan request disegel ujung ke ujung dengan kunci pasangan
laptop↔HP (AES-256-CBC + HMAC-SHA256). Relay hanya melihat id laptop, endpoint, ukuran, dan status.
Yang dijaga relay hanya *siapa boleh menautkan laptop*: lewat kode tim (`RELAY_TEAMS`) atau daftar id
(`RELAY_IDS`).

## Yang dibutuhkan

- VPS kecil apa saja (1 vCPU / 512 MB cukup) dengan Docker + Docker Compose, atau Node 18+.
- Nama domain (mis. `relay.domainmu.com`) yang mengarah ke VPS, dan HTTPS di depannya (Caddy, nginx +
  Let's Encrypt, atau Cloudflare Tunnel). Aplikasi hanya mau relay `https://` (kecuali `localhost`).

## 1. Buat kode tim

Kode tim 8–128 karakter, huruf/angka/tanda baca ASCII **tanpa spasi dan tanpa koma** (koma memisahkan
tim di `RELAY_TEAMS`). Buat yang acak:

```
openssl rand -base64 24          # 32 karakter, mis. 3qZ1…
# atau
node -e "console.log(require('crypto').randomBytes(24).toString('base64url'))"
```

## 2. Jalankan dengan Docker Compose

```
git clone https://github.com/<org>/agent-bridge.git
cd agent-bridge/relay
cat > .env <<'EOF'
RELAY_TEAMS=tim-inti:GANTI_DENGAN_KODE_ACAK
# RELAY_TEAMS=tim-inti:kode1,tim-mobile:kode2     (beberapa tim)
# RELAY_ADMIN=kunci-acak-lain                      (opsional, untuk /stats)
# RELAY_IDS=                                       (opsional, lihat di bawah)
# TRUST_CF=1                                       (lihat "IP klien" di bawah)
EOF
chmod 600 .env
docker compose up -d --build
curl -s http://127.0.0.1:8787/healthz      # {"ok":true,"laptops":0,"uptime":3}
```

`.env` di-.gitignore: jangan pernah di-commit. Container hanya mendengar di `127.0.0.1:8787`; dunia
luar masuk lewat reverse proxy HTTPS (langkah 3).

Tanpa Docker: `npm install --omit=dev && RELAY_TEAMS=tim-inti:KODE node server.js` (pakai systemd atau
pm2 supaya menyala lagi setelah reboot).

### Variabel lingkungan

| Variabel | Bawaan | Arti |
|---|---|---|
| `PORT` | `8787` | port HTTP/WebSocket |
| `HOST` | `0.0.0.0` | alamat dengar (di Compose dibatasi oleh `ports: 127.0.0.1:8787`) |
| `RELAY_TEAMS` | kosong | `nama:kode[,nama2:kode2]`. Laptop dengan header `X-Relay-Team` yang cocok boleh menaut. Kode di bawah 8 karakter diabaikan. `nama` hanya muncul di log. |
| `RELAY_IDS` | kosong | daftar id laptop (8–32 karakter hex, boleh awalan 8 karakter) yang boleh menaut **tanpa** kode tim, dipisah koma. |
| `RELAY_ADMIN` | kosong | kunci untuk `GET /stats` (header `X-Relay-Admin`). Kosong = `/stats` menjawab 404. |
| `TRUST_CF` | nyala (semua selain `0`) | ambil IP klien dari header `CF-Connecting-IP` (untuk batas laju per IP). |
| `RATE_X` | `600` | request HP per IP per menit |
| `RATE_LINK` | `20` | percobaan tautan laptop per IP per menit |
| `RELAY_LOG` | nyala | `0` mematikan log per request |

> **Penting:** kalau `RELAY_TEAMS` **dan** `RELAY_IDS` sama-sama kosong, relay **terbuka**: laptop mana
> pun boleh menaut (isi tetap tersegel, tapi orang lain bisa memakai bandwidth relaymu). Untuk relay
> publik selalu isi `RELAY_TEAMS`.

### IP klien (`TRUST_CF`)

Relay menghitung batas laju per IP. Di balik proxy, semua koneksi datang dari `127.0.0.1`, jadi IP asli
harus dikirim lewat header `CF-Connecting-IP`:

- **Cloudflare Tunnel / proxy Cloudflare**: biarkan `TRUST_CF=1` (header diisi Cloudflare).
- **Caddy / nginx sendiri**: biarkan `TRUST_CF=1` dan suruh proxy **menimpa** header itu dengan IP
  klien (contoh di bawah), supaya klien tidak bisa memalsukannya.
- **Port relay terbuka langsung ke internet** (tidak disarankan, tanpa HTTPS): set `TRUST_CF=0`.

## 3. HTTPS di depan relay

Relay memakai satu WebSocket panjang per laptop (`/link`, ping tiap 25 detik) dan request HP ke
`/x/<id>/phone/<nama>` yang bisa menunggu jawaban laptop sampai 90 detik. Jadi timeout baca proxy
harus **≥ 120 detik**, dan badan request sampai 1 MB.

### Caddy (paling ringkas, sertifikat otomatis)

`/etc/caddy/Caddyfile`:

```
relay.domainmu.com {
	reverse_proxy 127.0.0.1:8787 {
		header_up CF-Connecting-IP {remote_host}
		transport http {
			read_timeout 180s
			write_timeout 180s
		}
	}
}
```

Caddy meneruskan upgrade WebSocket sendiri. `systemctl reload caddy`.

### nginx

```
server {
    listen 443 ssl http2;
    server_name relay.domainmu.com;
    ssl_certificate     /etc/letsencrypt/live/relay.domainmu.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/relay.domainmu.com/privkey.pem;

    client_max_body_size 2m;

    location / {
        proxy_pass http://127.0.0.1:8787;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection $connection_upgrade;
        proxy_set_header Host $host;
        # Timpa, jangan teruskan nilai dari klien
        proxy_set_header CF-Connecting-IP $remote_addr;
        proxy_read_timeout 180s;
        proxy_send_timeout 180s;
        proxy_buffering off;
    }
}

# di blok http { }:
map $http_upgrade $connection_upgrade { default upgrade; '' close; }
```

Sertifikat: `certbot --nginx -d relay.domainmu.com`. Lalu `nginx -t && systemctl reload nginx`.

### Cloudflare Tunnel

`cloudflared tunnel` ke `http://127.0.0.1:8787` (atau `http://agent-bridge-relay:8787` kalau cloudflared
di Docker, lihat komentar di `docker-compose.yml`). WebSocket didukung tanpa pengaturan tambahan.

### Cek

```
curl -s https://relay.domainmu.com/healthz       # {"ok":true,"laptops":0,"uptime":…}
curl -s https://relay.domainmu.com/              # {"ok":true,"name":"tepi-relay"}
```

## 4. Bagikan ke tim: kode undangan

Anggota tim tidak perlu mengetik alamat dan kode tim terpisah. Buat satu **kode undangan** (`ab1-…`)
lalu kirim lewat jalur pribadi (DM, password manager), **bukan** grup publik:

- **Dari aplikasi** (paling mudah): di laptop admin, isi relay dan kode tim sekali di **Pengaturan ›
  HP dan akun › Koneksi**, lalu **Buat kode undangan › Salin**.
- **Dari terminal** (Node 16+), argumen: alamat relay, kode tim, nama tim (opsional):

  ```
  node -e 'const [r,t,n]=process.argv.slice(1);const o={r,t};if(n)o.n=n;console.log("ab1-"+Buffer.from(JSON.stringify(o)).toString("base64url"))' https://relay.domainmu.com KODE_TIM "Tim Inti"
  ```

- **Python 3**:

  ```
  python3 -c 'import base64,json,sys;o={"r":sys.argv[1],"t":sys.argv[2]};o.update({"n":sys.argv[3]} if len(sys.argv)>3 else {});print("ab1-"+base64.urlsafe_b64encode(json.dumps(o,separators=(",",":"),ensure_ascii=False).encode()).decode().rstrip("="))' https://relay.domainmu.com KODE_TIM "Tim Inti"
  ```

Anggota menempelkannya di island (Windows, langkah pertama) / halaman **Mulai** (macOS dan build Go),
atau di **Pengaturan › HP dan akun › Kode undangan tim › Gabung**. Untuk instalasi lewat skrip:
`AgentBridge.exe --join ab1-…` (Windows island) atau `agent-bridge join ab1-…` (build Go), saat
aplikasi tidak sedang berjalan. Format lengkap: [`docs/protocol.md`](../docs/protocol.md#team-invite-code-ab1-).

Siapa pun yang memegang kode undangan bisa menautkan laptop ke relay tim. Kode itu **tidak** membuka HP
atau sesi agen orang lain (masing-masing tersegel dengan kunci pasangan laptop↔HP-nya sendiri).

## 5. Ganti (rotasi) kode tim

Kalau kode bocor atau ada anggota keluar:

1. Buat kode baru (langkah 1), ganti di `.env`: `RELAY_TEAMS=tim-inti:KODE_BARU`.
   Supaya tidak ada yang terputus sekaligus, boleh sementara pasang dua:
   `RELAY_TEAMS=tim-inti:KODE_BARU,tim-lama:KODE_LAMA`, lalu hapus yang lama setelah semua pindah.
2. `docker compose up -d` (container dibuat ulang dengan env baru). Laptop dengan kode lama ditolak
   (`relay menolak (403): cek kode tim` di aplikasi).
3. Buat kode undangan baru dan kirim ke anggota; mereka cukup **Gabung** lagi. HP tidak perlu dipasangkan
   ulang selama alamat relay sama.

## Log dan statistik

- `docker compose logs -f`: per request hanya waktu, `req`, 8 karakter awal id laptop, endpoint, dan
  status (`… req 1a2b3c4d phone/events 200`); tautan: `link up/down/refused` dengan id singkat dan nama
  tim. Isi request tidak pernah dicatat. `RELAY_LOG=0` mematikan baris per request.
- `GET /stats` (hanya kalau `RELAY_ADMIN` diisi): `curl -s -H "X-Relay-Admin: $RELAY_ADMIN"
  https://relay.domainmu.com/stats` → jumlah laptop, request, byte per laptop (id 8 karakter) dan per
  hari (7 hari terakhir). Hanya di memori; hilang saat restart.

## Batas

Badan request HP 1 MB, frame WebSocket 4 MB, 16 request menunggu per laptop, jawaban laptop ditunggu
90 detik (lalu 504). Laptop yang sama menaut ulang menggantikan tautan lamanya.

## Tes

```
npm install
npm test
```
