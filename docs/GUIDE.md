# The guide inside the app

`AlUmmahNow.VisualImporterUno/AlUmmahNow.VisualImporterUno/Guide/guide.json` is the whole guide, in English and Arabic. It is built into the app, so it works offline. When you add or change a page, a setting, a state or a message, change its entry in the same pull request: `GuideCompleteTests` fails until you do.

## What is in it

- **Sections** hold **topics**. A topic has a title, `what` it is, `when` to use it, `opens` (the places it describes, as in `Settings/EncodingCard`), `see` (topics to read next), `words` (what people may search for, in both languages) and `parts`.
- **Parts** are one of `steps`, `options`, `states`, `notes`, `files` (names as they are typed) or `compare` (Import beside Channel folders).
- **Items** have a `name` and a `text`; an option its `default`; a state what to `do` and the `messages` people read.

## How to write a text

- A text is a pair: `["English", "العربية"]`. One language alone does not load.
- `"@Key"` is a string the app already has. Use it for the name of a button or setting, so the guide always calls it what the app calls it. `{Key}` inside a text quotes that string.
- `messages` takes the keys of the app's messages. They are shown word for word, and search finds the entry by them.
- `covers` lists what else the entry explains: a control by its `x:Uid`, or by file and name (`SettingsPage.EncodeHere`), or a state (`FolderWork.Listing`).
- Short, plain sentences. No Latin letters or digits in the Arabic, and no separators in its numbers. Say what the app does, not how it is built. Check it against the code: `GuideFactsTests` compares the numbers and defaults.

## Links

- `<shell:HelpRow Topic="encoding">` around a card's title adds the question mark that opens that topic. `topic:entry` opens it at one entry, `in:settings` at a section.
- `<shell:AppLinkButton Opens="Settings/EncodingCard" TextKey="…" />` links to a card of a page by its `x:Name`.
- `AppLinkTests` follows every link.
