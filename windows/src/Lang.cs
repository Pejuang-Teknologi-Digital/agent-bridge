using System.Collections.Generic;

namespace AgentBridge
{
    // Indonesian in the source; English from this table when chosen. Missing entries stay Indonesian.
    static class Lang
    {
        public static bool English;

        public static void Use(string code) { English = code == "en"; }

        public static string T(string id)
        {
            string en;
            return English && id != null && Words.TryGetValue(id, out en) ? en : id;
        }

        public static string F(string id, params object[] args) { return string.Format(T(id), args); }

        static readonly Dictionary<string, string> Words = new Dictionary<string, string>
        {
            { "baru saja", "just now" }, { " mnt lalu", " min ago" }, { " jam lalu", " h ago" }, { " hari lalu", " d ago" },
            { "Siap", "Ready" }, { "Berpikir", "Thinking" }, { "Menunggu izin di terminal", "Waiting for permission in the terminal" },
            { "Menunggu balasan dari HP", "Waiting for a reply from the phone" }, { "Perintah dari HP", "Command from phone" },
            { "Balasan dari HP", "Reply from phone" }, { "Perintah dari HP ke {0}", "Command from phone to {0}" },
            { "Balasan dari HP ke {0}", "Reply from phone to {0}" }, { "Antrean {0}", "Queued for {0}" },
            { "Sejenis diizinkan {0} menit", "Similar allowed for {0} min" },
            { "{0} pertanyaan", "{0} questions" }, { "{0} baris", "{0} lines" }, { "jalan di latar", "in background" },
            { "tanpa sandbox", "no sandbox" }, { "batas {0} dtk", "{0} s limit" }, { " · semua kemunculan", " · every match" },
            { "ganti {0} baris jadi {1} baris", "replace {0} lines with {1}" }, { "tulis {0} baris", "write {0} lines" },
            { "{0} perubahan", "{0} edits" }, { "ubah sel notebook", "edit notebook cell" }, { "{0} berkas berubah", "{0} files changed" },
            { "{0} perintah", "{0} commands" }, { "{0} gagal", "{0} failed" }, { " (pilih beberapa)", " (pick several)" },
            { "Baca", "Read" }, { "Tulis", "Write" }, { "Cari", "Search" }, { "Cari berkas", "Find files" }, { "Buka web", "Open web" },
            { "Cari web", "Web search" }, { "Pertanyaan", "Question" }, { "Rencana", "Plan" },
            { "Port hook ", "Hook port " }, { " sudah dipakai aplikasi lain", " is used by another app" }, { "Port HP tidak bisa dibuka", "Phone port could not open" },
            { "relay menolak (403): cek kode tim", "relay refused (403): check the team code" },
            { "Alamat relay harus https://", "Relay address must be https://" }, { "Kode tim 8-128 karakter, tanpa spasi", "Team code: 8-128 characters, no spaces" },
            { "mati", "off" }, { "alamat belum diisi", "no address yet" }, { "tersambung", "connected" }, { "menyambung ulang · ", "reconnecting · " },
            { "menyambung…", "connecting…" },
            // Island
            { "Izinkan", "Allow" }, { "Tolak", "Deny" }, { "Selalu", "Always" }, { "Sejenis 10 mnt", "Similar 10 min" }, { "Terminal", "Terminal" },
            { "Kirim", "Send" }, { "Setujui rencana", "Approve plan" }, { "Lanjut", "Next" }, { "Lainnya…", "Other…" },
            { "Selesai", "Done" }, { "Gagal", "Failed" }, { "Agen", "Agents" }, { "Belum ada sesi agen", "No agent sessions yet" },
            { "HP tersambung", "Phone connected" }, { "HP belum dipasangkan", "Phone not paired" }, { "HP terputus", "Phone offline" },
            { "Pindai dengan app Agent Bridge di HP", "Scan with the Agent Bridge app on your phone" }, { "Kode berlaku 5 menit", "Code valid for 5 minutes" },
            { "Hubungkan semua", "Connect all" }, { "Agen yang ditemukan", "Agents found" }, { "Tidak ada agen ditemukan", "No agents found" },
            { "Siap dipakai", "Ready to use" }, { "Lewati", "Skip" }, { "Tutup", "Close" }, { "HP dipasangkan", "Phone paired" },
            { "Antrean dari HP", "Queued from phone" }, { "Berjalan", "Working" }, { "Menunggu", "Waiting" },
            // Tray and settings
            { "Pasangkan HP", "Pair phone" }, { "Pengaturan", "Settings" }, { "Keluar", "Quit" }, { "Hubungkan agen", "Connect agents" },
            { "Hubungkan", "Connect" }, { "Lepas", "Disconnect" }, { "terhubung", "connected" }, { "belum", "not yet" }, { "tidak ada", "not found" },
            { "HP", "Phone" }, { "Lupakan HP", "Forget phone" }, { "Lanjutan", "Advanced" }, { "Pakai relay (HP dari mana saja)", "Use relay (phone from anywhere)" },
            { "Alamat relay", "Relay address" }, { "Kode tim", "Team code" }, { "Simpan relay", "Save relay" },
            { "Juga lewat Wi-Fi yang sama (lebih cepat)", "Also over the same Wi-Fi (faster)" },
            { "Balas agen dari HP (tahan Stop)", "Reply to agents from the phone (hold Stop)" }, { "Tunggu balasan (detik)", "Wait for reply (seconds)" },
            { "Antrean perintah dari HP", "Command queue from the phone" }, { "Jalan saat Windows mulai", "Start with Windows" },
            { "Bahasa", "Language" }, { "Tema terang", "Light theme" }, { "Relay", "Relay" }, { "Tersimpan", "Saved" },
            { "HP harus di Wi-Fi yang sama", "Phone must be on the same Wi-Fi" },
            { "diam", "idle" }, { "diam — dikirim saat sesi dipakai lagi", "idle — sent when the session is used again" },
            { "Temukan sesi Claude yang sudah berjalan", "Find Claude sessions already running" },
            { "Tampilkan percakapan di HP", "Show the conversation on the phone" },
            { "Halaman sesi di HP memuat isi percakapan agen dari transkrip (hanya dibaca)", "The phone session page shows the agent conversation from its transcript (read only)" },
            { "Cari WSL", "Find WSL" }, { "Skrip SSH", "SSH script" }, { "Claude di WSL", "Claude in WSL" },
            // Settings (Tepi-style window)
            { "HP dan akun", "Phone & account" }, { "Agen coding", "Coding agents" }, { "Notifikasi", "Notifications" },
            { "Pasangkan HP untuk menyetujui izin dan membalas agen dari mana saja.", "Pair your phone to approve and reply to agents from anywhere." },
            { "Hubungkan agen di PC ini supaya izin dan hasilnya muncul di island dan HP.", "Connect agents on this PC so requests and results show on the island and phone." },
            { "Atur kabar dari agen di PC dan di HP.", "Choose how agents keep you posted, on the PC and the phone." },
            { "Pasangkan HP lain", "Pair another phone" }, { "HP lama berhenti menerima izin dan kabar", "The old phone stops getting requests and news" },
            { "Pasangkan", "Pair" }, { "Koneksi", "Connection" }, { "8-128 karakter", "8-128 characters" }, { "Status relay", "Relay status" },
            { "Simpan", "Save" }, { "Sambung dari mana saja (relay)", "Connect from anywhere (relay)" },
            { "HP tersambung lewat internet, tidak cuma Wi-Fi", "The phone connects over the internet, not just Wi-Fi" },
            { "Juga lewat Wi-Fi yang sama", "Also over the same Wi-Fi" }, { "Lebih cepat saat HP dan PC satu jaringan", "Faster when phone and PC share a network" },
            { "Agen di PC ini", "Agents on this PC" }, { "belum terhubung", "not connected" }, { "tidak terpasang di PC ini", "not installed on this PC" },
            { "Cari distro", "Find distros" }, { "Mencari…", "Searching…" }, { "Tidak ada distro WSL", "No WSL distros" },
            { "Agen di WSL", "Agents in WSL" }, { "Pasang hook di setiap distro WSL yang punya agen", "Install hooks in every WSL distro with an agent" },
            { "Agen lewat SSH", "Agents over SSH" }, { "Skrip untuk agen di mesin lain lewat ssh -R", "Script for agents on other machines via ssh -R" },
            { "Buat skrip", "Make script" }, { "Sesi yang dibuka sebelum Agent Bridge jalan ikut muncul", "Sessions opened before Agent Bridge started show up too" },
            { "Dari HP", "From the phone" }, { "mnt", "min" },
            { "Tunggu balasan dari HP saat agen selesai", "Wait for a phone reply when an agent finishes" },
            { "Agen menahan Stop dan menunggu perintah berikutnya dari HP", "The agent holds Stop and waits for your next command from the phone" },
            { "Batas tunggu balasan", "Reply wait limit" },
            { "Perintah dari HP masuk antrean saat agen sibuk dan dikirim begitu agen siap lagi", "Phone commands queue while the agent is busy and go out as soon as it is ready" },
            { "Izinkan sejenis", "Allow similar" },
            { "Tombol \"Sejenis\" di kartu izin meloloskan perintah yang mirip selama 10 menit, di PC maupun HP", "The \"Similar\" button on a request lets alike commands through for 10 minutes, on PC and phone" },
            { "Umum", "General" }, { "Gelap", "Dark" }, { "Terang", "Light" }, { "Tema", "Theme" },
            { "Agen selesai", "Agent finished" }, { "Kabari di PC", "Tell me on the PC" }, { "Kartu di island saat agen selesai atau berhenti", "A card on the island when an agent finishes or stops" },
            { "Kabari di HP", "Tell me on the phone" }, { "Notifikasi ke HP yang dipasangkan", "A notification on the paired phone" },
            { "Island", "Island" }, { "Kabar di island", "News on the island" },
            { "File, clipboard, balasan dan antrean yang masuk dari HP muncul sebentar di island", "Files, clipboard, replies and queued commands from the phone show briefly on the island" },
            { "Suara agen", "Agent sounds" }, { "Saat agen minta izin atau selesai", "When an agent asks or finishes" },
            { "Senyap saat layar penuh", "Quiet in full screen" },
            { "Island sembunyi saat game atau video layar penuh; kartu izin tetap muncul", "The island hides during full-screen games or video; requests still show" },
            { "Kode baru", "New code" }, { "Bridge belum jalan", "Bridge is not running" }, { "lewat relay, dari mana saja", "via relay, from anywhere" },
            { "Berlaku {0}:{1:00} · {2}", "Valid {0}:{1:00} · {2}" }, { "Berlaku {0}:{1:00}", "Valid {0}:{1:00}" },
            { "Buka app Agent Bridge di HP, ketuk Pasangkan, lalu pindai kode ini.", "Open Agent Bridge on your phone, tap Pair, then scan this code." },
            
            // Island (Tepi-style)
            { " dtk", " s" }, { " jam ", " h " }, { "Menunggu izin", "Waiting for permission" }, { "Berhenti, ada galat · ", "Stopped with an error · " },
            { "Selesai · ", "Done · " }, { "Menunggu balasanmu", "Waiting for your reply" }, { " punya rencana", " has a plan" }, { " minta izin", " asks permission" },
            { "berisiko: ", "risky: " }, { "Terlalu panjang untuk island. Baca utuh di terminal.", "Too long for the island. Read it whole in the terminal." },
            { "Gulir untuk membaca {0} baris lagi.", "Scroll to read {0} more lines." }, { "Masih ada {0} baris lagi. Baca utuh di terminal.", "{0} more lines. Read it whole in the terminal." },
            { "Lanjut rencanakan", "Keep planning" }, { "Apa yang perlu diubah? (boleh kosong)", "What should change? (optional)" }, { "Sejenis", "Similar" }, { " bertanya", " asks" }, { "pilih beberapa", "pick several" },
            { "pilih satu", "pick one" }, { "Lainnya: ", "Other: " }, { "Jawab di terminal", "Answer in terminal" }, { "Jawaban lain", "Other answer" },
            { "Pakai", "Use" }, { "Server hook mati", "Hook server is down" }, { "Terhubung: ", "Connected: " }, { "Belum terhubung", "Not connected yet" },
            { "{0} antre", "{0} queued" }, { "bekerja · ", "working · " }, { "menunggu izin", "waiting for permission" }, { "selesai · ", "done · " },
            { "siap", "ready" }, { "ditutup · ", "closed · " }, { "Agen yang ditemukan di PC ini", "Agents found on this PC" },
            { "Tampilkan island", "Show island" }, { "Sembunyikan island", "Hide island" },
            // Protocol 6: status line, idle eyes, island position
            { "Pindahkan AgentBridge.exe ke folder tanpa $ atau `", "Move AgentBridge.exe to a folder without $ or `" },
            { "Tepi juga memasang hook di Claude Code ini: izin bisa muncul dua kali. Pakai salah satu saja.", "Tepi also hooks this Claude Code: requests may show twice. Use only one of them." },
            { "konteks {0}%", "context {0}%" }, { "7h", "7d" }, { "5 jam", "5 h" }, { "7 hari", "7 days" }, { "reset ", "resets " },
            { "Kuota paket Claude", "Claude plan usage" }, { "Sesi berjalan", "Live sessions" },
            { "Mata saat diam", "Eyes when idle" }, { "Berkedip dan melirik; jam kalau dimatikan", "They blink and glance; the clock when off" },
            { "Mata mengikuti kursor", "Eyes follow the pointer" }, { "Mata malu saat isi password", "Shy eyes on password fields" }, { "Transparansi kaca", "Glass transparency" },
            { "Seberapa tembus badan island", "How see-through the island body is" }, { "Pekat", "Solid" },
            { "Memejam saat kolom password aktif; isinya tidak dibaca", "Squeezed shut while a password box has focus; nothing typed is read" }, { "Posisi island", "Island position" },
            { "Seret island ke kiri atau kanan, juga ke layar lain", "Drag the island left or right, or to another screen" },
            { "Kembalikan ke tengah", "Back to the middle" },
            // Team invite code
            { "Gabung tim", "Join a team" }, { "Gabung", "Join" }, { "Tempel kode undangan dari admin tim", "Paste the invite code from your team admin" },
            { "Tempel kode undangan tim", "Paste the team invite code" }, { "Lewati (Wi-Fi saja)", "Skip (Wi-Fi only)" },
            { "Kode undangan tim", "Team invite code" }, { "Dari admin tim, diawali ab1-", "From your team admin, starts with ab1-" },
            { "Relay dan kode tim terisi sendiri", "Fills in the relay address and team code" }, { "Tergabung ke tim {0} · ", "Joined team {0} · " },
            { "Tergabung · ", "Joined · " }, { "Undang anggota tim", "Invite team members" }, { "Satu kode berisi alamat relay dan kode tim", "One code with the relay address and team code" },
            { "Buat kode undangan", "Create invite code" }, { "Salin lalu kirim ke anggota tim", "Copy it and send it to team members" },
            { "Siapa pun yang punya kode ini bisa memakai relay tim. Bagikan hanya ke anggota tim.", "Anyone with this code can use the team relay. Share it only with team members." },
            { "Salin", "Copy" }, { "Tersalin", "Copied" }, { "Kode undangan", "Invite code" },
            { "Tempel kode undangan tim dulu.", "Paste the team invite code first." },
            { "Ini bukan kode undangan Agent Bridge (harus diawali ab1-).", "This is not an Agent Bridge invite code (it starts with ab1-)." },
            { "Kode undangan terlalu panjang.", "The invite code is too long." },
            { "Kode undangan rusak atau terpotong. Salin ulang seluruh kodenya.", "The invite code is damaged or cut off. Copy the whole code again." },
            { "Alamat relay di kode undangan tidak valid (harus https://).", "The relay address in the invite code is not valid (must be https://)." },
            { "Kode tim di kode undangan harus 8-128 karakter tanpa spasi.", "The team code in the invite code must be 8-128 characters, no spaces." },
            // Stop held for the phone
            { "Menunggu HP · {0}:{1:00}", "Waiting for phone · {0}:{1:00}" },
            { "Tekan Esc di terminal untuk mengetik sendiri", "Press Esc in the terminal to type yourself" },
        };
    }
}
