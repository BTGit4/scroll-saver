# How Scroll Saver works

Scroll Saver scrolls through a chat a bit at a time, reads the text on screen after each scroll, and joins it all into one `.txt` file. There are two versions: a desktop app for any window, and a browser bookmark for websites.

## The basic idea

Both versions repeat the same loop:

1. **Read** the text currently showing.
2. **Join** it to what has been collected so far.
3. **Scroll** a little further.
4. **Wait** for the app to catch up, then go again.

The join is the important part. Each scroll is small enough that the new screen still shows some lines from the last one. Scroll Saver finds where those shared lines match and only adds the lines above them. That is how it avoids duplicates without knowing anything about the app it is reading.

It stops by itself when scrolling brings nothing new for about 7 seconds, which normally means it has reached the top.

## Desktop app (`ScrollSaver.exe`)

1. You drag a box around the messages. Only what is inside the box gets read.
2. It works out which app is under the box, brings it to the front and parks the mouse there.
3. It picks a way to read the text (see below) and waits until the first screen can be read.
4. It scrolls with the mouse wheel, reading after each scroll.
5. It saves to `Documents\Scroll Saver`, named after the window title and the time.

### Two ways of reading

| | Exact text | Read screen |
|---|---|---|
| How | Asks Windows accessibility for the real text | Takes a picture and reads it with Windows' built-in OCR |
| Accuracy | Exact. Emoji are kept where the app supplies them (not tested on real apps) | Good, but can misread characters and drops emoji |
| Works on | Browsers, browser-based apps, most normal Windows apps | Anything visible |

**Auto**, the default, tries both on the first screen and uses exact text if the app provides it.

### Safety behaviour

- **One app only.** It only reads and scrolls the app it started on. If another window covers the box, it pauses and leaves the mouse alone. After 60 seconds covered, it stops and saves.
- **Esc stops it.** Whatever it has so far is saved.
- **Autosave.** It writes the file every 25 scrolls, so a crash loses little.
- **Skipped text is flagged.** If a new screen does not join up with the old one, it waits, then steps back a notch at a time until they meet. If they never meet, it writes a `possible gap` line at that spot.

## Browser bookmark (`scroll-saver.js`)

1. You click the bookmark on a chat page. A small panel appears.
2. It highlights the largest scrollable area on the page. You can pick a different one by clicking it.
3. It scrolls that area and reads the text straight from the page, so the text is always exact.
4. When it reaches the top, the browser downloads the `.txt` file.

It also pauses when the tab is in the background, because browsers stop drawing hidden tabs.

## What it can do

- Save a whole conversation as plain text, oldest message first.
- Work on apps that only keep the visible messages loaded and fetch older ones as you scroll.
- Scroll up (chats) or down (ordinary pages).
- Run at Slow, Normal or Fast speed.
- Remove temporary lines such as "Loading older messages" once the real text appears.
- Run with nothing installed. The exe is a single 36 KB file.

## Limitations

**Both versions**

- **Text only.** Images, videos, voice notes and attachments are not saved.
- **Plain lines.** The file is the text as it appears on screen. Bold, links and who-said-what structure are not kept beyond what the words show.
- **Nothing is expanded.** Collapsed messages, spoilers and "Read more" sections are saved as they appear.
- **Slow loading can end it early.** If older messages take longer than about 7 seconds to load, it assumes it has reached the top.
- **Long runs of identical lines** can confuse the join, because there is nothing to tell one screen from the next.
- **Site rules.** Some services do not allow automated scrolling. Use it on your own conversations.

**Desktop app**

- **Windows 10 and 11 only.**
- **It takes over the mouse.** You cannot use the PC for anything else while it runs.
- **The chat must stay visible.** It cannot run minimised or in the background.
- **Read screen is not exact.** Expect the odd wrong character, and no emoji.
- **Apps run as administrator** cannot be scrolled unless Scroll Saver is also run as administrator.
- **Moving pictures slow the finish.** With a GIF or video inside the box, it takes up to 45 seconds to decide it has reached the top.
- **Unsigned.** Windows may show a warning if the exe is copied to another PC.

**Browser bookmark**

- **Websites only.** It cannot read desktop apps.
- **The tab must stay in front.**
- **Nothing is saved until the end.** Closing the tab before saving loses the text.
- **Some sites block bookmarks like this.** The install page has a copy-and-paste fallback.
- **Newest-first chats.** A site that keeps its messages in reverse order internally may come out jumbled. This has not been tested.

## What has been tested

Everything was tested on a fake chat page that loads older messages in batches, the way real chat apps do.

| Version | Result |
|---|---|
| Browser bookmark | 3,390 of 3,390 lines, in order |
| Desktop, exact text | 678 of 678 lines, in order, about a minute |
| Desktop, read screen | 676 of 678 lines; the 2 missing were cut off by the edge of the box |

It has not been tested on the real Discord, WhatsApp or Instagram apps.
