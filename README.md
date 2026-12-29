# DupeCleaner

A small Windows program that finds identical files across two sets of folders and removes the copies you don't want.

- Matches by content (size, then a quick start/end check, then full SHA-256)
- Keeps the oldest created, the newest created, or the copy in a chosen set
- Each set can hold several folders, each with or without its subfolders
- Cleans up to the Recycle Bin, to another folder, or permanently

## Build

Run `build.cmd`. It uses the C# compiler included with Windows, so no SDK is needed.

## Use

Run `DupeCleaner.exe`, optionally with one folder for each set as arguments:

    DupeCleaner.exe "D:\Photos" "E:\Backup"
