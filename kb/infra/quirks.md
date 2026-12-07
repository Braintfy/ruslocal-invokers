---
id: infra/quirks
title: Windows, PowerShell, Git Bash and GUI-check quirks on the owner PC
read_when: a script, shell command or screenshot behaves strangely
owns: []
sources: [session experience 2026-12]
updated: 2026-12-08
---
- **Shells:** the agent shell is Git Bash; the owner runs PowerShell 5.1. Paths contain a space
  (`C:\Users\Firayzer\russlocal invokers`): always quote, and prefer `$PSScriptRoot`-relative defaults over passing
  paths from Git Bash to `powershell -File` (arguments with spaces can split).
- **PowerShell 5.1:** `cli` is an alias of Clear-Item and shadows a function named `Cli`; native args strip JSON
  quotes; `ConvertFrom-Json` arrays must be iterated with `foreach`; anything a function writes to the pipeline
  becomes its return value; files with Cyrillic need a UTF-8 BOM; console output redirected from Git Bash is cp866
  (`iconv -f cp866 -t utf-8` to read logs).
- **Python heredocs in Git Bash:** `"\n"` / `"\t"` inside a quoted heredoc can arrive as real newlines/tabs in the
  written file. Write patch scripts to a file, or build the escape with `chr(92)`, then `py_compile` the result.
- **Line endings:** C# sources are CRLF (some older files LF); keep each file's existing style.
- **.NET:** use `work\dotnet-sdk-10.0.302\dotnet.exe`; build projects one by one (the .sln restore and a custom
  `DOTNET_CLI_HOME` inside a worktree fail with NU1100).
- **Real GUI screenshots:** copy `src\InvokersRu.Cli\bin\Release\net10.0\*` and the GUI output into one scratch folder
  under `work\`, start the EXE, call `SetProcessDPIAware()` before `GetWindowRect` + `PrintWindow(hwnd, dc, 2)`
  (otherwise the capture is cropped). To show another game folder, set `HKCU\Software\InvokersRu\RuntimeCacheRoot`
  temporarily and restore it afterwards; build test folders from hard links of `work\translation-pipeline\snapshots`.
  Delete the scratch folder after the check.
- **Tray/autostart tests** write `HKCU\Software\InvokersRu` values (`AutoUpdate`, `LastAutoCheckUtc`,
  `AutoGameFilesStamp`, `NotifiedPatcherVersion`, `AutoUpdateOffered`) and `HKCU\...\CurrentVersion\Run\InvokersRu`;
  record the values before and restore them after. A bare `WM_CLOSE` is treated as Task Manager closing (exits);
  emulate the X button with `WM_SYSCOMMAND/SC_CLOSE`.
- **Game processes** may be running on the owner PC (the owner plays); never close them.
