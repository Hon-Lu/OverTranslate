<div align="center">
  <p>
    🌐
    <strong><a href="README.md">English</a></strong>
    &nbsp;｜&nbsp;
    <strong>繁體中文 ✓</strong>
    &nbsp;｜&nbsp;
    <strong><a href="README.zh-Hans.md">简体中文</a></strong>
    &nbsp;｜&nbsp;
    <strong><a href="README.ja.md">日本語</a></strong>
    &nbsp;｜&nbsp;
    <strong><a href="README.ko.md">한국어</a></strong>
  </p>

  <br/>

  <p>
    <a href="https://hon-lu.github.io/OverTranslate/"><img src="docs/images/ui/btn-site.svg" alt="前往官方網站" /></a>
  </p>

  <h1>
    <img src="docs/images/icon.svg" width="180" alt="OverTranslate Icon"/>
    <br/>
    OverTranslate
  </h1>
  <p>一款適合遊戲、漫畫、影音與日常使用的 Windows 螢幕翻譯工具，支援截圖翻譯、即時翻譯等功能，譯文可直接覆蓋在原文上。</p>

  <p>
    <img src="https://img.shields.io/github/v/release/Hon-Lu/OverTranslate?style=for-the-badge&label=latest%20release" alt="Latest release" />
    <img src="https://img.shields.io/badge/license-MIT-22C55E?style=for-the-badge" alt="License MIT" />
    <img src="https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/Hon-Lu/github-statcards/main/badges/overtranslate-downloads.json" alt="Total downloads" />
  </p>

  <p>
    <a href="https://github.com/Hon-Lu/OverTranslate/releases/latest/download/OverTranslate-win-Setup.exe"><img src="docs/images/ui/btn-setup.svg" alt="下載 Windows 安裝版（推薦）" /></a>
    &nbsp;
    <a href="https://github.com/Hon-Lu/OverTranslate/releases/latest/download/OverTranslate-win-Portable.zip"><img src="docs/images/ui/btn-portable.svg" alt="下載免安裝版（Portable）" /></a>
  </p>

  <p>
    <img src="docs/images/readme-hero.png" alt="翻譯前後對照動畫：譯文直接覆蓋在原文上" />
    <br/>
    <sub>畫面來源：<a href="https://godotengine.org/blog/">Godot Engine Blog</a></sub>
  </p>

</div>

---

## 翻譯功能

OverTranslate 目前提供了五種翻譯功能，可依不同使用情境快速選擇：

- **[截圖翻譯](#截圖翻譯)** — 框選畫面內容，辨識並將譯文直接顯示在原畫面
- **[即時翻譯](#即時翻譯)** — 框選影片、遊戲或漫畫的內容，持續辨識並將譯文顯示在原畫面
- **[取詞翻譯](#取詞翻譯)** — 選取文字後開啟精簡翻譯小視窗，也可釘選常駐使用
- **[替換翻譯](#替換翻譯)** — 選取文字後按下快捷鍵，直接翻譯並取代原文
- **[文字翻譯](#文字翻譯)** — 使用完整翻譯視窗，支援文字輸入、語言互換與文字朗讀

> 🌐 **OverTranslate 支援多國語言介面。README 中的應用程式圖片統一以繁體中文顯示，實際介面可切換不同語言。**

---

## 截圖翻譯

**程式可以直接關閉主視窗並常駐在系統匣**，平常不需要一直把視窗開著，  
需要翻譯時按下快捷鍵（預設 Ctrl + Alt + A），框選想翻譯的畫面即可。
> 適用於網頁、PDF、圖片、漫畫、影音、遊戲介面等各種無法直接選取文字的畫面。

![翻譯比對圖.png](docs/images/翻譯比對圖.png)

| 原文 | 翻譯結果 |
|------|----------|
| ![截圖翻譯0-前.png](docs/images/截圖翻譯0-前.png) | ![截圖翻譯0-後.png](docs/images/截圖翻譯0-後.png) |
| ![截圖翻譯1-前.png](docs/images/截圖翻譯1-前.png) | ![截圖翻譯1-後.png](docs/images/截圖翻譯1-後.png) |
| ![截圖翻譯2-前.png](docs/images/截圖翻譯2-前.png) | ![截圖翻譯2-後.png](docs/images/截圖翻譯2-後.png) |

> 以上翻譯對比皆為 OverTranslate 實機執行結果。

> 圖片來源：第一組漫畫原圖為 AI 生成；第二組漫畫取自 [こうしす！＠IT支線](https://atmarkit.itmedia.co.jp/ait/articles/2604/02/news010.html)；第三組取自 [Closers 官網](https://www.naddic.co.kr/ko/cls/index)。

### 工具列 - 其他功能

框選完成後，可透過工具列使用以下功能：

- **複製文字**：直接將辨識出的文字複製到剪貼簿，無需進行翻譯
- **截圖**：將框選畫面複製到剪貼簿，也可在設定中開啟「儲存截圖」，同步保存圖片檔案
- **標記**：可使用畫筆、文字等工具直接在截圖上標記，並透過截圖功能複製或儲存畫面內容
- **設定**：自動翻譯、截圖後自動關閉、儲存截圖等設定

![截圖翻譯-標記.png](docs/images/截圖翻譯-標記.png)

---

## 即時翻譯

適合 **影片字幕、遊戲畫面、漫畫閱讀** 等需要持續翻譯的情境。框選需要翻譯的區域後，會持續辨識畫面內容，  
文字變動時自動更新譯文並顯示在原本的位置。

畫面來源分為 **螢幕擷取** 與 **視窗擷取** 兩種模式：  
螢幕擷取需 Windows 11 24H2 以上，視窗擷取需 Windows 10 1903 以上。

![即時翻譯功能預覽.png](docs/images/即時翻譯功能預覽.png)

> 遊戲畫面來源：[《寶可夢 火紅/葉綠》](https://pokemon.fandom.com/wiki/File:Thunderbolt_FRLG.png)

### 翻譯區塊 (框選)

在區塊的模式旁選擇**自動**，翻頁時會依文字判斷橫排或直排。也可以選擇**橫排**或**直排**來固定方向。新畫的區塊會沿用上次的選擇，已儲存的框選配置會保留各區塊的設定。

> 即時翻譯快捷鍵（預設 Ctrl + Alt + S）：未啟動時按下開始框選，框選時再按一次開始翻譯；翻譯進行中可暫停 / 繼續。  
> 翻譯中可透過浮動視窗列切換翻譯服務與語言、調整模式與外觀，或隱藏譯文查看原畫面，不必關閉即時翻譯。

以下依畫面類型展示：
#### 字幕・漫畫
影音字幕、遊戲劇情對話、漫畫文字等連續閱讀的內容。

| 框選 | 翻譯結果 |
|------|----------|
| ![即時翻譯1-對話遊戲框.png](docs/images/即時翻譯1-對話遊戲框.png) | ![即時翻譯1-對話遊戲翻譯.png](docs/images/即時翻譯1-對話遊戲翻譯.png) |
| ![即時翻譯2-對話遊戲框.png](docs/images/即時翻譯2-對話遊戲框.png) | ![即時翻譯2-對話遊戲翻譯.png](docs/images/即時翻譯2-對話遊戲翻譯.png) |
| ![即時翻譯1-漫畫框.png](docs/images/即時翻譯1-漫畫框.png) | ![即時翻譯1-漫畫翻譯.png](docs/images/即時翻譯1-漫畫翻譯.png) |
| ![即時翻譯-漫畫框.png](docs/images/即時翻譯-漫畫框.png) | ![即時翻譯-漫畫翻譯.png](docs/images/即時翻譯-漫畫翻譯.png) |

> 以上翻譯對比皆為 OverTranslate 實機執行結果。

> 圖片來源：第一組遊戲畫面來源：[Hades](https://store.steampowered.com/app/1145360/)；第二組遊戲畫面來源：[《魔法少女的魔女審判》](https://store.steampowered.com/app/3101040)；第三組四格漫畫原作出自 [@kiyo_mariari](https://x.com/kiyo_mariari/status/2101991547877429535?s=20)；第四組漫畫原圖為 AI 生成。

#### 遊戲・介面
遊戲畫面、聊天室、選單與介面文字。

![即時翻譯-聊天室比對圖.png](docs/images/即時翻譯-聊天室比對圖.png)

| 框選 | 翻譯結果 |
|------|----------|
| ![即時翻譯1-遊戲翻譯框.png](docs/images/即時翻譯1-遊戲翻譯框.png) | ![即時翻譯1-遊戲翻譯.png](docs/images/即時翻譯1-遊戲翻譯.png) |
| ![即時翻譯-遊戲翻譯框.png](docs/images/即時翻譯-遊戲翻譯框.png) | ![即時翻譯-遊戲翻譯.png](docs/images/即時翻譯-遊戲翻譯.png) |

> 圖片來源：聊天室遊戲畫面來源：[Phantasy Star Online 2 New Genesis](https://store.steampowered.com/app/1056640/Phantasy_Star_Online_2_New_Genesis/)；選單遊戲畫面來源：[FINAL FANTASY IV Complete Collection](https://game.watch.impress.co.jp/docs/news/417727.html)。

### 原文對照

透過浮動視窗列的「原文對照」功能，可保留原始畫面，並將譯文顯示於獨立對照框中，方便比對原文與翻譯結果。
> 對照框可自由拖曳、縮放或個別關閉。

| 框選 | 翻譯結果 |
|------|----------|
| ![即時翻譯-原文對照0-前.png](docs/images/即時翻譯-原文對照0-前.png) | ![即時翻譯-原文對照0-後.png](docs/images/即時翻譯-原文對照0-後.png) |

> 影片來源：[millsage「everscape」](https://www.youtube.com/watch?v=nPv1dBYawZQ)

---

## 取詞翻譯
> 快捷鍵（預設 `Ctrl + C + C`，按住 Ctrl 連按兩下 C）可在任何畫面上直接開啟。

選取文字後按下快捷鍵，會自動帶入並翻譯；未選取文字時，也可以直接輸入內容。  
切換至其他視窗時會自動關閉；若需要持續顯示，可將視窗釘選。

![選詞翻譯.png](docs/images/選詞翻譯.png)

---

## 替換翻譯
> 快捷鍵（預設 `Ctrl + Alt + E`），使用翻譯時不會開啟任何視窗。

選取文字後按下快捷鍵，翻譯結果會直接貼上取代原文 (僅適用於可輸入文字的欄位，非輸入區域則無法貼上)。

![快速翻譯.png](docs/images/快速翻譯.png)

---

## 文字翻譯

**輸入文字後即可翻譯**，來源與目標語言可快速互換；  
內建文字轉語音（TTS），支援朗讀原文與翻譯結果。

![翻譯視窗預覽.png](docs/images/翻譯視窗預覽.png)

---

## 設定

![設定頁.png](docs/images/設定頁.png)

- **介面語言**：繁體中文 / 简体中文 / English / 日本語 / 한국어 / Русский，首次啟動時依 Windows 顯示語言決定
- **快捷鍵**：每個功能都可自訂，支援組合鍵、單一按鍵（F1 ~ F24、Pause、Scroll Lock）、連按兩下（Ctrl + Ctrl、Ctrl + C + C）、滑鼠中鍵／側鍵與遊戲手把按鍵；另有 **開啟翻譯視窗**（預設 `Ctrl + Alt + W`）可隨時叫出主視窗
- **辨識模型**：管理需要另外下載的 [辨識語言](#辨識語言ocr) 與漫畫直排模型
- **翻譯服務**：選擇要使用的翻譯服務；DeepL、AI 翻譯 (本地) 與 OpenAI 也可在此進行設定
- **模型存放位置**：下載的辨識模型與 AI 模型可改存到其他磁碟，位於 **進階設定**

> Log 僅儲存在本機，不會自動上傳；開啟 **記錄詳細資訊** 後的內容也同樣只會保留在本機。回報問題時，可於設定頁按下 **匯出診斷資訊** 與 **上傳**。

---

### 翻譯 API

**一般服務**：安裝後即可使用，不需註冊或申請金鑰。

- Google 翻譯 (標準)
- Google 翻譯 (Beta)
- Bing 翻譯
- Microsoft 翻譯 **(預設)**
- 有道翻譯
- 騰訊翻譯
- Yandex 翻譯

**可自訂服務**：需自備金鑰、服務位址，或下載模型（見下方「系統需求」）。

- DeepL
- AI 翻譯 (本地)
- OpenAI
  
提供「自動備援」機制（適用於 **截圖翻譯**、**即時翻譯**、**取詞翻譯** 與 **替換翻譯**）：  
翻譯失敗或回應過慢時，會先用同一個服務重試，仍然無法翻譯才切換到其他可用的翻譯服務。實際使用的引擎顯示於工具列。
![備援.png](docs/images/備援.png)

> 使用 **DeepL** 與 AI 相關翻譯服務時，不會觸發備援機制。

### AI 翻譯

使用 AI 模型翻譯，會參考先前翻譯內容，讓連續字幕與對話中的人名、用詞及語氣更加一致。

![AI翻譯.png](docs/images/AI翻譯.png)

- **AI 翻譯 (本地)**：內建於 OverTranslate，使用獨立顯示卡執行，首次下載模型後即可離線翻譯，無須安裝其他工具或申請金鑰。支援自訂翻譯風格及匯入自訂 .gguf 模型。
- **OpenAI**：可連接 OpenAI 相容 API，使用 Ollama、LM Studio 等本機工具，或 OpenRouter 等雲端服務，並自行選擇模型與設定提示詞；本機架設方式可參考 [本地 LLM 架設教學](docs/guides/OLLAMA_GUIDE.md)。
- **詞彙表**：翻譯時優先使用指定詞彙，讓專有名詞保持一致。

### 辨識語言（OCR）

OCR 全程在本機執行，不會上傳圖片。中文、英文、日文、德文、西班牙文、法文、義大利文、葡萄牙文已內建；其他語言第一次選擇時會詢問是否下載模型，之後可在設定頁的 **辨識模型** 管理。

| 辨識語言 | 模型 | 取得方式 |
|----------|------|----------|
| 中文（繁／簡）、英文、日文、德文、西班牙文、法文、義大利文、葡萄牙文 | `PP-OCRv6_small_rec` | 內建 |
| 韓文 | `korean_PP-OCRv5_rec_mobile` | 下載（約 14 MB） |
| 俄文、烏克蘭文 | `cyrillic_PP-OCRv5_rec_mobile` | 下載（約 8 MB） |
| 泰文 | `th_PP-OCRv5_rec_mobile` | 下載（約 8 MB） |
| 阿拉伯文 | `arabic_PP-OCRv5_rec_mobile` | 下載（約 8 MB） |
| 日文直排（漫畫） | [comic-text-and-bubble-detector](https://huggingface.co/ogkalu/comic-text-and-bubble-detector)、[CRAFT](https://github.com/clovaai/CRAFT-pytorch)（MIT）、[manga-ocr-base-CPT-flex](https://huggingface.co/muscgab/manga-ocr-base-CPT-flex)（CC BY-NC-SA 4.0） | 下載（約 342 MB） |

所有語言共用文字偵測（PP-OCRv6_det_tiny）與方向分類（cls）模型，並透過 RapidOcrNet 使用 ONNX 執行。漫畫直排辨識預設使用顯示卡 (可在設定頁切換成 CPU)；其他辨識模型則皆使用 CPU。

---

## 系統需求

- **作業系統**：Windows 10 / 11
- **執行環境**：安裝檔已內含所需環境，不需另外安裝 .NET Runtime
- **漫畫直排模型**：可使用顯示卡或 CPU 執行。CPU 模式下每頁約需數秒，沒有獨立顯示卡的筆電也能使用，但會占用較多系統記憶體（約 1～1.8 GB，為顯示卡模式的兩倍左右）

使用以下翻譯服務時，需另外準備：

- **DeepL**：需至 [DeepL 官網](https://www.deepl.com/pro-api) 申請 API Key
- **AI 翻譯 (本地)**：需要獨立顯示卡，首次使用時可在設定頁下載所需模型與執行元件（模型約 2～15 GB），也支援匯入 .gguf 自訂模型
- **OpenAI**：需自備 OpenAI API 相容服務，Ollama、LM Studio 等本地 LLM 或 OpenRouter 等雲端服務皆可；本地 LLM 架設方式可參考 [本地 LLM 架設教學](docs/guides/OLLAMA_GUIDE.md)

---

## ☕ 支持專案

OverTranslate 是免費提供的 Windows 翻譯工具。  
如果這個專案對你有幫助，歡迎透過 [Buy Me a Coffee](https://buymeacoffee.com/hon.lu) 請我喝杯咖啡，支持後續開發與維護。

<p align="center">
  <a href="https://github.com/Hon-Lu/github-statcards"><img src="https://raw.githubusercontent.com/Hon-Lu/github-statcards/main/cards/overtranslate-downloads-history.zh-TW.svg" alt="累積下載次數與每日新增" /></a>
</p>

---

## 授權

本專案採用 [MIT License](https://opensource.org/license/mit) 授權。  
你可以自由使用、修改、散布本軟體，亦可用於商業用途；主要要求是在複製或散布時保留原始的版權聲明與 MIT 授權條款。  
完整授權內容請參閱 [LICENSE](LICENSE)。
