# Agent Bridge untuk Windows (island)

`AgentBridge.exe`: island kecil di tengah atas layar untuk agen coding (Claude Code, Codex CLI,
Gemini CLI, Claude di WSL/SSH). Kartu izin, pertanyaan, dan rencana muncul di island dan di app
Agent Bridge di HP; perintah dari HP antre dan dikirim saat agen berhenti (hook `Stop`).

Turunan [Tepi](https://github.com/odlaver/tepi) (MIT, © R. Revaldo Vabiansyah), hanya bagian agen.
Panduan pakai: `../README.md` bagian *Windows (island)*. Lisensi: `LICENSE`, `../NOTICE`.

## Build

```
build.cmd              :: build\AgentBridge.exe (.NET Framework 4.8, csc bawaan Windows)
tests\run.cmd          :: harness konsol, folder sementara, tanpa jendela
tools\make-icon.cmd    :: buat ulang src\AgentBridge.ico dari src\Brand.cs
```

Build biasa tidak berisi relay atau kode tim; tim menempel kode undangan sekali (lihat `../README.md`,
*Gabung tim*). Skrip: `AgentBridge.exe --join ab1-…` saat aplikasi tidak berjalan.

## Data dan penanda

| | Agent Bridge (exe ini / build Go) | Tepi |
|---|---|---|
| Folder data | `%APPDATA%\agent-bridge` (`AGENT_BRIDGE_HOME` untuk tes) | `%APPDATA%\Tepi` |
| Mutex | `Local\AgentBridge.Running` | `Local\TepiIsland` |
| Port hook | acak 20000-59999, disimpan di `config.json` | 47821 |
| Hook Claude Code | header `X-Bridge-Token` | `X-Tepi-Token` |
| Hook Codex/Gemini/WSL | `AgentBridge.exe --ab-relay <agen>` | `Tepi.exe --relay <agen>` |
| Autostart | `HKCU\...\Run\AgentBridge` | `HKCU\...\Run\Tepi` |
| QR | `agentbridge://pair?...` | `tepi://pair?...` |
