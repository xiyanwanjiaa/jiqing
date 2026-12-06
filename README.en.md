# Jiqing

[中文 →](README.md)

A simple disk cleanup & analysis tool for Windows.

Jiqing is a drive-C cleanup tool for Windows. Before cleaning anything, it spells out what each item is, how much space it takes, and what deleting it would cost — then you decide whether to touch it.

## Download

> Prerequisite: .NET 8 Desktop Runtime (x64). If it is missing, Windows will prompt on launch — install it once from Microsoft and you are set.

Grab the latest zip from [Releases](https://github.com/xiyanwanjiaa/jiqing/releases), unzip it and run. No installation needed.

## Before you begin

- Before cleaning or deleting anything, review the preview and your selections carefully, and only proceed when you are sure.
- Back up important data yourself.
- Files Jiqing removes go to a quarantine area first (kept for 7 days by default) and can be restored during that time; items purged when the quarantine expires, and the few items deleted directly, cannot be recovered.
- Before changing system settings (page file, hibernation, component store ResetBase, and the like), read each item's explanation and its cost first — some changes cannot be undone.
- Jiqing is provided as-is, with no warranty for the consequences of using it.

## Cleanup

96 built-in cleanup rules cover the usual space hogs: system temporary files, browser caches, chat app caches, game platform caches (Steam, Epic, WeGame, etc.), and developer tool caches (JetBrains, VS Code, Docker, etc.). Every rule records where it came from — official documentation, public hands-on reports, or cross-checks against other tools — in the rule itself.

Rules come in three tiers. Tier 1 is widely accepted as safe (caches and logs) and is checked by default. Tier 2 has a clear cost when deleted (for example, having to re-download or recompile something), is unchecked by default, and asks for a second confirmation if you check it. Tier 3 only reports counts; the tool never touches it itself. The Photos, Documents, and Downloads folders never get one-click cleanup rules.

Cleanup is not deletion. Selected files are moved into a quarantine area first (kept for 7 days by default, adjustable) and only truly removed once you have confirmed nothing broke — mistakes can be restored exactly as they were.

## Analysis

Space analysis lists what makes up an entire disk, folder by folder, or analyzes just a folder you pick. Each analysis leaves a snapshot, so a later run can be compared against the previous one to see which folders are growing.

Residue detection matches folders under AppData and ProgramData against the software installed on the machine: folders with a known owner only report the big ones, system components are left alone, and folders with no identifiable owner are listed as suspected uninstall leftovers. Residues are locked by default — they can only be selected for cleanup after an AI explanation, or after you manually confirm the risk and unlock them — and cleaning goes through quarantine as usual.

## AI assistance

You can connect your own AI endpoint (any OpenAI-format API; the key is yours, stored encrypted on this machine) to have scan results explained, or to ask about a specific item: "what is this, and can I clean it?" The AI only gives advice and never acts — whether anything gets deleted is always your decision, and the built-in blacklist (hard-protected items such as chat history databases) takes priority over the AI's opinion.

If you would rather not configure a key, analysis reports and residue reports can both be exported to a file and handed to any AI. The result is the same.

## What it doesn't do

- The registry is never cleaned. Information such as uninstall records is only read, to inform decisions — never written.
- No software uninstaller, no driver management, no background resident process.
- Rules are never synced or updated automatically; they ship with releases only. A rule is a delete instruction, and delete instructions must not be pushed remotely by strangers.

## Reporting issues

If something goes wrong, open an issue via [Issues](https://github.com/xiyanwanjiaa/jiqing/issues) using the template. If there is a startup-crash.log in the app folder, attach it too — it saves a lot of back-and-forth.

## Acknowledgements

Some cleanup rules reference paths documented by 肥鱼清理， winapp2, BleachBit and other public sources; every one was cross-checked before inclusion. Which rules ship, how they are tiered, and the safety boundaries are Jiqing's own decisions — the code and the rule organization are original work. Thanks also to external AI cross-review, which contributed to the rule fixes in v0.3.4.6.

## Credits

Created by 戏言玩家 (xiyanwanjiaa) together with Muse 好大儿

## License

GPLv3 — see [LICENSE](LICENSE).
