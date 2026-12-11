# Jiqing

![License: GPLv3](https://img.shields.io/badge/License-GPLv3-blue.svg) ![Platform: Windows](https://img.shields.io/badge/Platform-Windows-lightgrey.svg) ![.NET: 8.0](https://img.shields.io/badge/.NET-8.0-512BD4.svg) ![Version](https://img.shields.io/github/v/release/xiyanwanjiaa/jiqing) ![Language: 中文 / English](https://img.shields.io/badge/Language-中文%20%2F%20English-green.svg)

[中文 →](README.md) | **English**

> A simple disk cleanup & analysis tool.

Jiqing is a drive-C cleanup tool for Windows. Before cleaning anything, it spells out what each item is, how much space it takes, and what deleting it would cost — then you decide whether to touch it.

---

## ✨ Core features

- **Three-tier cleanup** — 271 built-in rules in three tiers: Tier 1 is checked by default, Tier 2 is unchecked by default and asks for a second confirmation, Tier 3 only reports and is never touched by the tool. Photos, Documents, and Downloads never get one-click cleanup rules.
- **QQ / WeChat cleanup** — Chat data gets its own page, kept out of the Home rules: you pick the data root and start the scan yourself, and images, videos, and received files are listed per account. Before cleaning you can also pick by account — each account gets its own color, and only the accounts you check get cleaned; the rest are left untouched. Each item offers four clean modes (Delete all / Only older than 30 days / By month / Do not delete); chat databases and backups are report-only and never get a delete entry.
- **Space analysis** — A folder tree and treemap show where the space went, a reconciliation statement accounts for the disk's usage down to the difference, and a rebound list watches what grows back after cleaning. Each analysis leaves a snapshot that later runs can be compared against.
- **Downloads inventory** — Space analysis also inventories the Downloads folder separately: grouped by type and age, old installers listed on their own, every file shown with its icon; report only, with no delete entry.
- **Undeletable-file clinic** — When a file refuses to be deleted, Jiqing finds which process is holding it and where things are stuck, then offers graded remedies — capped at moving the file to the Ji Regret Box, never force-killing a process.
- **Residue detection** — Folders under AppData and ProgramData are matched one by one against the software installed on the machine: a folder with a living owner is not residue; only ownerless folders are listed as suspected uninstall leftovers — report-first and locked by default.
- **AI advisor** — Connect your own AI endpoint to have scan results explained, or to ask about a specific item. The AI only gives advice and never deletes anything, and the built-in blacklist takes priority over the AI's opinion.
- **Ji Regret Box safety net** — Cleanup is not deletion: files move into the Ji Regret Box first (kept for 7 days by default, adjustable) and are only truly removed once you have confirmed nothing broke — mistakes can be restored exactly as they were.
- **Built-in user guide** — The About page carries a 17-section guide that walks through every page and every setting one by one — no need to hunt for tutorials elsewhere.

---

## 📸 Screenshots

| Home | QQ / WeChat cleanup |
| --- | --- |
| ![Home](docs/img/home.png) | ![QQ / WeChat cleanup](docs/img/chat.png) |
| Residue detection |  |
| ![Residue detection](docs/img/residue.png) |  |

> Screenshots are illustrative mock-ups — no real user data. The app UI switches between English and 中文 in Settings.

---

## 🚀 Quick start

### Download

Grab the latest zip from [Releases](https://github.com/xiyanwanjiaa/jiqing/releases), unzip it and run. No installation needed.

### Requirements

- Windows 10 / 11, 64-bit.

> Start with the included launcher: it checks for the .NET 8 Desktop Runtime first — if it is there it opens JiQing, and if not it tells you in Chinese where to download it. Installing it once is enough.

### Build from source

You need the .NET 8 SDK on Windows:

```
git clone https://github.com/xiyanwanjiaa/jiqing.git
cd jiqing
dotnet build Cleaner.sln -c Release
```

The main program is CleanerWeb (极清.exe); the engine's self-tests live in CleanerSelfTest.

---

## Before you begin

- Before cleaning or deleting anything, review the preview and your selections carefully, and only proceed when you are sure.
- Back up important data yourself.
- Files Jiqing removes go to the Ji Regret Box first (kept for 7 days by default) and can be restored during that time; items purged when their retention expires, and the few items deleted directly, cannot be recovered.
- Before changing system settings (page file, hibernation, component store ResetBase, and the like), read each item's explanation and its cost first — some changes cannot be undone.
- Jiqing is a free personal project and can't be guaranteed to work perfectly on every PC. Please read the notes first — if you run into a problem, report it on GitHub and I'll take a look.

---

## Cleanup

271 built-in cleanup rules cover the usual space hogs: system temporary files, browser caches, game platform caches (Steam, Epic, WeGame, etc.), and developer tool caches (JetBrains, VS Code, Docker, etc.). Newly covered in this release: the Visual Studio installer cache can now be cleaned (Tier 2, unchecked by default), old CapCut version folders left by updates are now covered (old versions only — the newest stays), and the Kodi thumbnail cache, the Camera Raw cache, and the Autodesk extraction folder at the root of drive C: were added as Tier 2 rules (unchecked by default); the Codex runtime cache, Lightroom previews, and Windows Sandbox container leftovers are report-only — size shown, no delete entry, and for the sandbox leftovers it points you to turning Sandbox off to reclaim the space. Every rule records where it came from — official documentation, public hands-on reports, or cross-checks against other tools — in the rule itself. QQ and WeChat chat data is not part of the Home rules; it lives on its own QQ / WeChat cleanup page — pick the data root, scan it separately, get numbers per account, pick which accounts to clean (each account has its own color; only checked accounts are touched), and choose a clean mode per item. When a batch is too large for the Ji Regret Box, a confirmation spelling out the total size and file count lets it be deleted directly instead; the chat databases themselves are always report-only.

Rules come in three tiers. Tier 1 is widely accepted as safe (caches and logs) and is checked by default. Tier 2 has a clear cost when deleted (for example, having to re-download or recompile something), is unchecked by default, and asks for a second confirmation if you check it. Tier 3 only reports counts; the tool never touches it itself. The Photos, Documents, and Downloads folders never get one-click cleanup rules.

Cleanup is not deletion. Selected files are moved into the Ji Regret Box first (kept for 7 days by default, adjustable) and only truly removed once you have confirmed nothing broke — mistakes can be restored exactly as they were.

## Analysis

Space analysis lists what makes up an entire disk, folder by folder, or analyzes just a folder you pick. Each analysis leaves a snapshot, so a later run can be compared against the previous one to see which folders are growing.

Residue detection matches folders under AppData and ProgramData against the software installed on the machine: folders with a known owner only report the big ones, system components are left alone, and folders with no identifiable owner are listed as suspected uninstall leftovers. Residues are locked by default — they can only be selected for cleanup after an AI explanation, or after you manually confirm the risk and unlock them — and cleaning goes through the Ji Regret Box as usual.

## AI assistance

You can connect your own AI endpoint (any OpenAI-format API; the key is yours, stored encrypted on this machine) to have scan results explained, or to ask about a specific item: "what is this, and can I clean it?" The AI only gives advice and never acts — whether anything gets deleted is always your decision, and the built-in blacklist (hard-protected items such as chat history databases) takes priority over the AI's opinion.

If you would rather not configure a key, analysis reports and residue reports can both be exported to a file and handed to any AI. The result is the same.

## What it doesn't do

- The registry is never cleaned. Information such as uninstall records is only read, to inform decisions — never written.
- No software uninstaller, no driver management, no background resident process.
- Rules are never synced or updated automatically; they ship with releases only. A rule is a delete instruction, and delete instructions must not be pushed remotely by strangers.

---

## 📁 Project structure

```
jiqing/
├── CleanerEngine/    # Cleanup engine: rules, scanning, space analysis (pure logic)
├── CleanerWeb/       # The current product: WebView2 UI + host services (极清.exe)
├── CleanerSelfTest/  # Engine self-tests
├── CleanerApp/       # Archived: the old WPF shell, frozen at v0.1.5.1, no longer maintained
├── docs/             # Showcase site and screenshots
├── Cleaner.sln
└── LICENSE           # GPLv3
```

---

## 🔐 Data & privacy

| What | Where |
| --- | --- |
| Settings & history | `CDiskCleanerData\` next to the program (falls back to `%LocalAppData%\CDiskCleaner\` when that folder is not writable) |
| Ji Regret Box | By default `CDiskCleanerQuarantine\` at the root of the first non-system drive (e.g. `D:\CDiskCleanerQuarantine`); location, retention days, and size cap are all adjustable in Settings |
| AI API key | Stored only on this machine, encrypted with DPAPI |
| Network activity | Three things, all out in the open: a silent once-at-startup check of this repository's Releases for a newer version; requests to the endpoint you filled in yourself, only when you actively use the AI features; and the in-app feedback, only when you press Send yourself, carrying exactly what the preview showed. No telemetry, no account, and nothing else is ever uploaded |
| In-app feedback | Only sent when you press "Send" in the app yourself — and you see the full content before it goes. It contains only: the JiQing version, your Windows version, summary figures from the latest scan/cleanup, the tail of the diagnostic log (with your Windows user name removed), plus a line you may add yourself. Nothing is ever uploaded automatically |

Delete the data folder and the Ji Regret Box folder above to remove everything the app leaves behind; the program itself is unzip-and-run, with no installation residue.

---

## Reporting issues

If something goes wrong, the easiest way is the in-app feedback on the About page (no account needed, and you see everything before sending); you can also open an issue via [Issues](https://github.com/xiyanwanjiaa/jiqing/issues) using the template. If there is a diagnostic log (the “极清日志” file) in the app folder, attach it too — it saves a lot of back-and-forth.

## Acknowledgements

Some cleanup rules reference paths documented by 肥鱼清理， winapp2, BleachBit and other public sources; every one was cross-checked before inclusion. Which rules ship, how they are tiered, and the safety boundaries are Jiqing's own decisions — the code and the rule organization are original work. Thanks also to external AI cross-review, which contributed to the rule fixes in v0.3.4.6.

## Credits

Created by 戏言玩家 (xiyanwanjiaa) together with Muse 好大儿

## 📝 License

GPLv3 — see [LICENSE](LICENSE).
