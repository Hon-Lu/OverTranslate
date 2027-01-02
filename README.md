<div align="center">
  <p>
    🌐
    <strong>English ✓</strong>
    &nbsp;｜&nbsp;
    <strong><a href="README.zh-Hant.md">繁體中文</a></strong>
    &nbsp;｜&nbsp;
    <strong><a href="README.zh-Hans.md">简体中文</a></strong>
    &nbsp;｜&nbsp;
    <strong><a href="README.ja.md">日本語</a></strong>
    &nbsp;｜&nbsp;
    <strong><a href="README.ko.md">한국어</a></strong>
  </p>

  <br/>

  <p>
    <a href="https://hon-lu.github.io/OverTranslate/"><img src="docs/images/ui/btn-site.en.svg" alt="Visit the website" /></a>
  </p>

  <h1>
    <img src="docs/images/icon.svg" width="180" alt="OverTranslate Icon"/>
    <br/>
    OverTranslate
  </h1>
  <p>A Windows screen translator for games, manga, comics, videos and everyday use — screenshot translation, real-time translation and more, overlaid right on the original text.</p>
  <p>一款適合遊戲、漫畫、影音與日常使用的 Windows 螢幕翻譯工具，支援截圖翻譯、即時翻譯等功能，譯文可直接覆蓋在原文上。</p>

  <p>
    <img src="https://img.shields.io/github/v/release/Hon-Lu/OverTranslate?style=for-the-badge&label=latest%20release" alt="Latest release" />
    <img src="https://img.shields.io/badge/license-MIT-22C55E?style=for-the-badge" alt="License MIT" />
    <img src="https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/Hon-Lu/github-statcards/main/badges/overtranslate-downloads.json" alt="Total downloads" />
  </p>

  <p>
    <a href="https://github.com/Hon-Lu/OverTranslate/releases/latest/download/OverTranslate-win-Setup.exe"><img src="docs/images/ui/btn-setup.en.svg" alt="Download the Windows installer (recommended)" /></a>
    &nbsp;
    <a href="https://github.com/Hon-Lu/OverTranslate/releases/latest/download/OverTranslate-win-Portable.zip"><img src="docs/images/ui/btn-portable.en.svg" alt="Download the portable version" /></a>
  </p>

  <p>
    <img src="docs/images/readme-hero.png" alt="Animated before/after comparison: the translation is overlaid right on the original text" />
    <br/>
    <sub>Source: <a href="https://godotengine.org/blog/">Godot Engine Blog</a></sub>
  </p>

</div>

---

## Translation Features

OverTranslate currently offers five translation features, so you can pick the one that suits what you are doing:

- **[Screenshot Translation](#screenshot-translation)** — select an area of the screen; the text is recognised and the translation is shown right on it
- **[Real-time Translation](#real-time-translation)** — select an area of a video, a game or a comic; the text is recognised continuously and the translation is shown right on it
- **[Quick Lookup](#quick-lookup)** — select some text and a compact translation popup opens; it can be pinned to stay on screen
- **[In-place Translation](#in-place-translation)** — select some text and press the hotkey to translate it and replace it in place
- **[Text Translation](#text-translation)** — the full translation window, with text input, swapping languages and reading aloud

> 🌐 **OverTranslate has a multilingual interface. The screenshots in this README show it in Traditional Chinese or English; the interface language is switchable in the app.**

---

## Screenshot Translation

**The main window can be closed so the app just sits in the system tray**, there's no need to keep the window open all the time.  
When you need a translation, press the hotkey (default Ctrl + Alt + A) and select the area you want to translate.
> Works on web pages, PDFs, images, comics, videos, game interfaces, and any other screen where text can't be selected directly.

![Translation comparison](docs/images/翻譯比對圖.png)

| Source text | Translation |
|------|----------|
| ![截圖翻譯0-前.png](docs/images/截圖翻譯0-前.png) | ![截圖翻譯0-後.png](docs/images/截圖翻譯0-後.png) |
| ![截圖翻譯1-前.png](docs/images/截圖翻譯1-前.png) | ![截圖翻譯1-後.png](docs/images/截圖翻譯1-後.png) |
| ![截圖翻譯2-前.png](docs/images/截圖翻譯2-前.png) | ![截圖翻譯2-後.png](docs/images/截圖翻譯2-後.png) |

> All translation comparisons above are real results from running OverTranslate.

> Image sources: the first comic's original artwork is AI-generated; the second comic is from [こうしす！＠IT支線](https://atmarkit.itmedia.co.jp/ait/articles/2604/02/news010.html); the third is from the [Closers official website](https://www.naddic.co.kr/ko/cls/index).

### Toolbar - Other Features

Once the selection is done, the toolbar offers:

- **Copy text:** copies the recognized text straight to the clipboard, no translation needed
- **Screenshot:** copies the selected area to the clipboard, and also saves an image file when "Save screenshots" is turned on in the settings
- **Annotate:** mark up the capture directly with the pen, text and other tools, then copy or save what you drew with Screenshot
- **Settings:** Auto-translate, Close after screenshot, Save screenshots and more

![截圖翻譯-標記.png](docs/images/截圖翻譯-標記.png)

---

## Real-time Translation

Ideal for **video subtitles, game screens and comics**, and other situations that need continuous translation. After selecting the area, the screen content is recognized continuously, and the translation updates automatically in the original position whenever the text changes.

There are two capture modes, **screen capture** and **window capture**:  
screen capture needs Windows 11 24H2 or later, window capture needs Windows 10 1903 or later.

![Real-time translation feature preview](docs/images/即時翻譯功能預覽_en.png)

> Game screen source: [Pokémon FireRed / LeafGreen](https://pokemon.fandom.com/wiki/File:Thunderbolt_FRLG.png)

### Translation Blocks (area selection)

Choose **Auto** next to a block’s mode to detect horizontal or vertical text as you turn pages. Choose **Horizontal** or **Vertical** to lock the direction. New blocks remember your last choice, and saved layouts keep each block’s setting.

> The real-time translation hotkey (default Ctrl + Alt + S) starts selecting blocks when it isn't running, and starts translating when pressed again during selection; while translating, it pauses / resumes.  
> While translating, the floating bar lets you switch the translation service and languages, adjust the mode and appearance, or hide the translation to see the original screen — there's no need to shut down real-time translation.

Examples by screen type:
#### Subtitles & Comics
Video subtitles, game story dialogue, comic lettering and other text meant to be read straight through.

| Selection | Translation result |
|-----------|--------------------|
| ![Real-time translation1 - dialogue game selection](docs/images/即時翻譯1-對話遊戲框.png) | ![Real-time translation1 - dialogue game result](docs/images/即時翻譯1-對話遊戲翻譯.png) |
| ![Real-time translation2 - dialogue game selection](docs/images/即時翻譯2-對話遊戲框.png) | ![Real-time translation2 - dialogue game result](docs/images/即時翻譯2-對話遊戲翻譯.png) |
| ![Real-time translation1 - comic selection](docs/images/即時翻譯1-漫畫框.png) | ![Real-time translation1 - comic result](docs/images/即時翻譯1-漫畫翻譯.png) |
| ![Real-time translation - comic selection](docs/images/即時翻譯-漫畫框.png) | ![Real-time translation - comic result](docs/images/即時翻譯-漫畫翻譯.png) |

> All translation comparisons above are real results from running OverTranslate.

> Image sources: the first game screen is from [Hades](https://store.steampowered.com/app/1145360/); the second game screen is from [Magical Girl Witch Trials](https://store.steampowered.com/app/3101040); the third, a four-panel comic, is by [@kiyo_mariari](https://x.com/kiyo_mariari/status/2101991547877429535?s=20); the fourth comic's original artwork is AI-generated.

#### Games & UI
Game screens, chat windows, menus and interface text.

![Real-time translation - chat comparison](docs/images/即時翻譯-聊天室比對圖.png)

| Selection | Translation result |
|-----------|--------------------|
| ![Real-time translation - game chat selection](docs/images/即時翻譯1-遊戲翻譯框.png) | ![Real-time translation - game chat result](docs/images/即時翻譯1-遊戲翻譯.png) |
| ![Real-time translation - game selection](docs/images/即時翻譯-遊戲翻譯框.png) | ![Real-time translation - game result](docs/images/即時翻譯-遊戲翻譯.png) |

> Image sources: the chat game screen is from [Phantasy Star Online 2 New Genesis](https://store.steampowered.com/app/1056640/Phantasy_Star_Online_2_New_Genesis/); the menu game screen is from [FINAL FANTASY IV Complete Collection](https://game.watch.impress.co.jp/docs/news/417727.html).

### Compare with Original

Turn on "Compare with original" from the floating bar to keep the original screen as it is and show the translation in a separate compare box, so the original and the translation are easy to check against each other.
> The compare box can be dragged, resized or closed individually.

| Selection | Translation result |
|-----------|--------------------|
| ![Real-time translation - compare with original, selection](docs/images/即時翻譯-原文對照0-前.png) | ![Real-time translation - compare with original, result](docs/images/即時翻譯-原文對照0-後.png) |

> Video source: [millsage「everscape」](https://www.youtube.com/watch?v=nPv1dBYawZQ)

## Quick Lookup
> The hotkey (default `Ctrl + C + C`: hold Ctrl and press C twice) opens it on top of whatever is on screen.

Select some text and press the hotkey and it is picked up and translated straight away; with nothing selected, you can type the text in yourself.  
The window closes itself when you switch to another window; pin it if you need it to stay on screen.

![Quick lookup](docs/images/選詞翻譯.png)

---

## In-place Translation
> The hotkey (default `Ctrl + Alt + E`); translating opens no window at all.

Select some text and press the hotkey: the translation is pasted straight over it (only in fields that accept typed text; nothing can be pasted outside an input area).

![Quick translate](docs/images/快速翻譯.png)

---

## Text Translation

**Type text and it is translated right away**, and the source and target languages can be swapped in one click;  
built-in text to speech (TTS) reads both the original text and the translation aloud.

![Translation window preview](docs/images/翻譯視窗預覽_en.png)

---

## Settings

![Settings page](docs/images/設定頁_en.png)

- **Interface language**: Traditional Chinese / Simplified Chinese / English / Japanese / Korean / Russian; on first launch it follows your Windows display language
- **Shortcuts**: every feature's shortcut can be changed — key combinations, single keys (F1 ~ F24, Pause, Scroll Lock), double presses (Ctrl + Ctrl, Ctrl + C + C), the middle or side mouse buttons, and gamepad buttons all work. There is also **Open window** (default `Ctrl + Alt + W`) to bring up the main window at any time
- **Recognition models**: manage the [recognition languages](#recognition-languages-ocr) and manga vertical-text models that are downloaded separately
- **Translation services**: choose which translation services to use; DeepL, AI (Local) and OpenAI are also configured here
- **Model location**: move the downloaded recognition models and AI models to another drive, under **Advanced**

> Logs are stored on your machine only and are never uploaded automatically; what **Record detailed information** adds also stays on your machine. To report a problem, press **Export diagnostics** and **Upload** on the settings page.

---

### Translation APIs

**General services**: work right after installing — no account or API key needed.

- Google Translate (Standard)
- Google Translate (Beta)
- Bing Translator
- Microsoft Translator **(default)**
- Youdao Translate
- Tencent Translate
- Yandex

**Customizable services**: bring your own API key or endpoint, or download a model (see "System Requirements" below).

- DeepL
- AI (Local)
- OpenAI
  
An "automatic fallback" mechanism is provided (it applies to **screenshot translation**, **real-time translation**, **Quick Lookup** and **In-place Translation**):
when a translation fails or responds too slowly, the app first retries the same service, and switches to another available translation service only if it still cannot translate. The engine actually in use is shown in the toolbar.
![Fallback](docs/images/備援.png)

> The fallback mechanism is not triggered when using **DeepL** or the AI translation services.

### AI translation

Translates with an AI model that takes earlier translations into account, so names, terms and tone stay consistent across continuous subtitles and dialogue.

![AI translation](docs/images/AI翻譯_en.png)

- **AI (Local)**: built into OverTranslate and runs on a dedicated graphics card. Once a model is downloaded the first time, translation works offline — no other tools to install, no API key to apply for. Supports custom translation styles and importing your own .gguf models.
- **OpenAI**: connects to any OpenAI-compatible API, whether a local tool such as Ollama or LM Studio or a cloud service such as OpenRouter, with your own choice of model and prompt; for a local setup, see the [local LLM setup guide](docs/guides/OLLAMA_GUIDE.en.md).
- **Glossary**: specified terms are used first when translating, so names and terms stay consistent.

### Recognition languages (OCR)

OCR runs entirely on your PC, and images are never uploaded. Chinese, English, Japanese, German, Spanish, French, Italian, and Portuguese are built in; for any other language, you'll be asked whether to download its model the first time you pick it, and you can manage them later under **Recognition models** in Settings.

| Language | Model | How to get it |
|----------|-------|---------------|
| Chinese (Traditional / Simplified), English, Japanese, German, Spanish, French, Italian, Portuguese | `PP-OCRv6_small_rec` | Built in |
| Korean | `korean_PP-OCRv5_rec_mobile` | Download (about 14 MB) |
| Russian, Ukrainian | `cyrillic_PP-OCRv5_rec_mobile` | Download (about 8 MB) |
| Thai | `th_PP-OCRv5_rec_mobile` | Download (about 8 MB) |
| Arabic | `arabic_PP-OCRv5_rec_mobile` | Download (about 8 MB) |
| Vertical Japanese (manga) | [comic-text-and-bubble-detector](https://huggingface.co/ogkalu/comic-text-and-bubble-detector), [CRAFT](https://github.com/clovaai/CRAFT-pytorch) (MIT), [manga-ocr-base-CPT-flex](https://huggingface.co/muscgab/manga-ocr-base-CPT-flex) (CC BY-NC-SA 4.0) | Download (about 342 MB) |

All languages share the text detection (PP-OCRv6_det_tiny) and orientation classification (cls) models, run by RapidOcrNet with ONNX. Manga vertical-text recognition uses the graphics card by default (it can be switched to the CPU on the settings page); all other recognition models run on the CPU.

---

## System Requirements

- **Operating system**: Windows 10 / 11
- **Runtime**: the installer already bundles everything needed — no separate .NET Runtime installation required
- **Manga vertical-text models**: run on either the graphics card or the CPU. In CPU mode each page takes a few seconds, so laptops without a dedicated graphics card can use it too, but it uses more system memory (about 1–1.8 GB, roughly twice the graphics card mode)

The following translation services require some extra setup:

- **DeepL**: apply for an API key on the [DeepL website](https://www.deepl.com/pro-api)
- **AI (Local)**: requires a dedicated graphics card; the first time, download the model (about 2–15 GB) and the runtime from the settings page. Importing your own .gguf models is also supported
- **OpenAI**: requires your own OpenAI-compatible API service — a local LLM such as Ollama or LM Studio, or a cloud service such as OpenRouter; for setting up a local LLM, see the [local LLM setup guide](docs/guides/OLLAMA_GUIDE.en.md)

---

## ☕ Support the Project

OverTranslate is a free Windows translation tool.  
If this project helps you, feel free to buy me a coffee on [Buy Me a Coffee](https://buymeacoffee.com/hon.lu) and support its continued development and maintenance.

<p align="center">
  <a href="https://github.com/Hon-Lu/github-statcards"><img src="https://raw.githubusercontent.com/Hon-Lu/github-statcards/main/cards/overtranslate-downloads-history.svg" alt="Total downloads and daily growth" /></a>
</p>

---

## License

This project is licensed under the [MIT License](https://opensource.org/license/mit).
You may freely use, modify, and distribute this software, including for commercial purposes; the main requirement is that the original copyright notice and the MIT License text be retained in all copies or distributions.
See [LICENSE](LICENSE) for the full license text.
