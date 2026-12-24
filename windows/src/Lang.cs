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
            { "Cari WSL", "Find WSL" }, { "Skrip SSH", "SSH script" }, { "Claude di WSL", "Claude in WSL" },
        };
    }
}
