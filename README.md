# DupeCleaner

A small Windows program that finds identical files across two folders and removes the copies you don't want.

- Matches by content (size, then a quick start/end check, then full SHA-256)
- Keeps the oldest created, the newest created, or the copy in a chosen folder
- Cleans up to the Recycle Bin, to another folder, or permanently

## Build

Run `build.cmd`. It uses the C# compiler included with Windows, so no SDK is needed.

## Use

Run `DupeCleaner.exe`, optionally with the two folders as arguments:

    DupeCleaner.exe "D:\Photos" "E:\Backup"
