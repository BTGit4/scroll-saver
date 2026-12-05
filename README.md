# Scroll Saver

Scrolls through a chat (or any long page) and saves all the text to a `.txt` file.

There are two versions. [HOW-IT-WORKS.md](HOW-IT-WORKS.md) explains how it works, what it can do and where it falls short.

## Desktop app (any window)

`ScrollSaver.exe` works on any app or browser on Windows 10/11. Nothing to install.

1. Open the chat and run `ScrollSaver.exe`.
2. Press **Select area** and drag a box around the messages.
3. Press **Start**. It scrolls with the mouse wheel until it reaches the top.
4. The file is saved in `Documents\Scroll Saver`.

Press **Esc** to stop. The chat has to stay visible while it runs, and it uses the mouse.

It reads text in one of two ways:

- **Exact text** asks Windows accessibility for the real text. Works in browsers and browser-based apps.
- **Read screen** uses Windows' built-in OCR. Works on anything visible, but can misread characters and drops emoji.
- **Auto** (the default) picks exact text when the app provides it.

To rebuild the exe, run `desktop\build.ps1`. It uses the C# compiler that ships with Windows.

## Browser bookmark (websites)

Open `install.html` in Chrome and drag the green button onto the bookmarks bar. Then open a chat in the browser, click the bookmark and press **Start**. The `.txt` file lands in Downloads.

## Files

| File | What it is |
|---|---|
| `ScrollSaver.exe` | The desktop app |
| `desktop/ScrollSaver.cs` | Its source |
| `desktop/build.ps1` | Rebuilds the exe |
| `scroll-saver.js` | The browser version |
| `install.html` | Installs the browser version as a bookmark |
| `test/sim.html` | A fake chat page used for testing |
