<div align="center">
  <p>
    🌐
    <strong><a href="README.md">English</a></strong>
    &nbsp;｜&nbsp;
    <strong><a href="README.zh-Hant.md">繁體中文</a></strong>
    &nbsp;｜&nbsp;
    <strong><a href="README.zh-Hans.md">简体中文</a></strong>
    &nbsp;｜&nbsp;
    <strong>日本語 ✓</strong>
    &nbsp;｜&nbsp;
    <strong><a href="README.ko.md">한국어</a></strong>
  </p>

  <br/>

  <p>
    <a href="https://hon-lu.github.io/OverTranslate/"><img src="docs/images/ui/btn-site.ja.svg" alt="公式サイトへ" /></a>
  </p>

  <h1>
    <img src="docs/images/icon.svg" width="180" alt="OverTranslate Icon"/>
    <br/>
    OverTranslate
  </h1>
  <p>ゲーム・漫画・動画から日常使いまで対応する Windows 用の画面翻訳ツール。キャプチャ翻訳やリアルタイム翻訳などに対応し、訳文を原文の上にそのまま重ねて表示できます。</p>

  <p>
    <img src="https://img.shields.io/github/v/release/Hon-Lu/OverTranslate?style=for-the-badge&label=latest%20release" alt="Latest release" />
    <img src="https://img.shields.io/badge/license-MIT-22C55E?style=for-the-badge" alt="License MIT" />
    <img src="https://img.shields.io/endpoint?url=https://raw.githubusercontent.com/Hon-Lu/github-statcards/main/badges/overtranslate-downloads.json" alt="Total downloads" />
  </p>

  <p>
    <a href="https://github.com/Hon-Lu/OverTranslate/releases/latest/download/OverTranslate-win-Setup.exe"><img src="docs/images/ui/btn-setup.ja.svg" alt="Windows インストーラーをダウンロード（推奨）" /></a>
    &nbsp;
    <a href="https://github.com/Hon-Lu/OverTranslate/releases/latest/download/OverTranslate-win-Portable.zip"><img src="docs/images/ui/btn-portable.ja.svg" alt="ポータブル版をダウンロード" /></a>
  </p>

  <p>
    <img src="docs/images/readme-hero.png" alt="翻訳前後の比較アニメーション：訳文が原文の上に重ねて表示されます" />
    <br/>
    <sub>画面の出典：<a href="https://godotengine.org/blog/">Godot Engine Blog</a></sub>
  </p>

</div>

---

## 翻訳機能

OverTranslate には 5 つの翻訳機能があり、その場に合ったものをすぐ選べます。

- **[キャプチャ翻訳](#キャプチャ翻訳)** — 画面の範囲を選ぶと、文字を読み取って訳文をその場に重ねて表示します
- **[リアルタイム翻訳](#リアルタイム翻訳)** — 動画・ゲーム・マンガの範囲を選ぶと、文字を読み取り続けて訳文をその場に重ねて表示します
- **[ポップアップ翻訳](#ポップアップ翻訳)** — テキストを選ぶと小さな翻訳ウィンドウが開きます。ピン留めして出したままにもできます
- **[置換翻訳](#置換翻訳)** — テキストを選んでショートカットキーを押すと、その場で訳文に置き換わります
- **[テキスト翻訳](#テキスト翻訳)** — 入力・言語の入れ替え・読み上げに対応した、通常の翻訳ウィンドウです

> 🌐 **OverTranslate は多言語インターフェースに対応しています。この README のスクリーンショットは繁体字中国語または英語の画面ですが、表示言語はアプリ内で切り替えられます。**

---

## キャプチャ翻訳

**メインウィンドウは閉じてタスクトレイに常駐できる**ので、ふだんは開いたままにしておく必要はありません。  
翻訳したいときにショートカットキー（既定 Ctrl + Alt + A）を押し、翻訳したい範囲を選ぶだけです。
> Web ページ、PDF、画像、漫画、動画、ゲームの画面など、文字を直接選択できない場面で使えます。

![翻訳の比較](docs/images/翻譯比對圖.png)

| 原文 | 翻訳結果 |
|------|----------|
| ![キャプチャ翻訳0-前](docs/images/截圖翻譯0-前.png) | ![キャプチャ翻訳0-後](docs/images/截圖翻譯0-後.png) |
| ![キャプチャ翻訳1-前](docs/images/截圖翻譯1-前.png) | ![キャプチャ翻訳1-後](docs/images/截圖翻譯1-後.png) |
| ![キャプチャ翻訳2-前](docs/images/截圖翻譯2-前.png) | ![キャプチャ翻訳2-後](docs/images/截圖翻譯2-後.png) |

> 上記の翻訳比較はすべて、OverTranslate を実際に動かした結果です。

> 画像の出典：1 組目のマンガの原画は AI 生成画像、2 組目のマンガは [こうしす！＠IT支線](https://atmarkit.itmedia.co.jp/ait/articles/2604/02/news010.html)、3 組目は [Closers 公式サイト](https://www.naddic.co.kr/ko/cls/index) から引用しています。

### ツールバー - そのほかの機能

範囲の選択が終わったあと、ツールバーから次の機能を使えます。

- **テキストをコピー**：認識したテキストをそのままクリップボードにコピーします。翻訳は不要です
- **スクリーンショット**：選んだ範囲をクリップボードにコピーします。設定の「スクリーンショットの保存」をオンにすると、画像ファイルとしても保存されます
- **マークアップ**：ペンやテキストなどのツールでキャプチャに直接書き込み、スクリーンショットでコピー・保存できます
- **設定**：自動翻訳、スクリーンショット後に閉じる、スクリーンショットを保存などの設定

![截圖翻譯-標記.png](docs/images/截圖翻譯-標記.png)

---

## リアルタイム翻訳

**動画の字幕やゲーム画面、マンガ**など、翻訳し続けたい場面に向いています。範囲を選ぶと画面の内容を読み取り続け、  
文字が変わるたびに訳文を更新して元の位置に表示します。

取り込み方法は **画面全体** と **ウィンドウ指定** の 2 つです。  
画面全体は Windows 11 24H2 以降、ウィンドウ指定は Windows 10 1903 以降が必要です。

![リアルタイム翻訳の機能プレビュー](docs/images/即時翻譯功能預覽_jp.png)

> ゲーム画面の出典：[『ポケットモンスター ファイアレッド・リーフグリーン』](https://pokemon.fandom.com/wiki/File:Thunderbolt_FRLG.png)

### 翻訳ブロック（範囲選択）

ブロックのモードの横で**自動**を選ぶと、ページをめくるたびに横書きか縦書きかを判定します。方向を固定するには**横書き**または**縦書き**を選びます。新しいブロックには前回の選択が適用され、保存したレイアウトではブロックごとの設定が維持されます。

> リアルタイム翻訳のショートカットキー（既定 Ctrl + Alt + S）は、停止中に押すとブロック選択を開始し、選択中にもう一度押すと翻訳を開始します。翻訳中は一時停止・再開できます。  
> 翻訳中もフローティングバーから翻訳サービスや言語の切り替え、モードや表示スタイルの調整ができ、訳文を非表示にして元の画面を確認することもできます。リアルタイム翻訳を終了する必要はありません。

画面の種類別に紹介します。
#### 字幕・マンガ
動画の字幕、ゲームのストーリー会話、マンガの文字など、続けて読む文章。

| 範囲選択 | 翻訳結果 |
|------|----------|
| ![リアルタイム翻訳1-セリフの範囲](docs/images/即時翻譯1-對話遊戲框.png) | ![リアルタイム翻訳1-セリフの訳文](docs/images/即時翻譯1-對話遊戲翻譯.png) |
| ![リアルタイム翻訳2-セリフの範囲](docs/images/即時翻譯2-對話遊戲框.png) | ![リアルタイム翻訳2-セリフの訳文](docs/images/即時翻譯2-對話遊戲翻譯.png) |
| ![リアルタイム翻訳1-マンガの範囲](docs/images/即時翻譯1-漫畫框.png) | ![リアルタイム翻訳1-マンガの訳文](docs/images/即時翻譯1-漫畫翻譯.png) |
| ![リアルタイム翻訳-マンガの範囲](docs/images/即時翻譯-漫畫框.png) | ![リアルタイム翻訳-マンガの訳文](docs/images/即時翻譯-漫畫翻譯.png) |

> 上記の翻訳比較はすべて、OverTranslate を実際に動かした結果です。

> 画像の出典：1 組目のゲーム画面は [Hades](https://store.steampowered.com/app/1145360/)、2 組目のゲーム画面は [『魔法少女ノ魔女裁判』](https://store.steampowered.com/app/3101040)、3 組目の 4 コマ漫画は [@kiyo_mariari](https://x.com/kiyo_mariari/status/2101991547877429535?s=20) さんの作品、4 組目のマンガの原画は AI 生成画像です。

#### ゲーム・UI
ゲーム画面、チャット、メニューや UI の文字。

![リアルタイム翻訳-チャットの比較](docs/images/即時翻譯-聊天室比對圖.png)

| 範囲選択 | 翻訳結果 |
|------|----------|
| ![リアルタイム翻訳-ゲームチャットの範囲](docs/images/即時翻譯1-遊戲翻譯框.png) | ![リアルタイム翻訳-ゲームチャットの訳文](docs/images/即時翻譯1-遊戲翻譯.png) |
| ![リアルタイム翻訳-ゲームの範囲](docs/images/即時翻譯-遊戲翻譯框.png) | ![リアルタイム翻訳-ゲームの訳文](docs/images/即時翻譯-遊戲翻譯.png) |

> 画像の出典：チャットのゲーム画面は [Phantasy Star Online 2 New Genesis](https://store.steampowered.com/app/1056640/Phantasy_Star_Online_2_New_Genesis/)、メニューのゲーム画面は [『ファイナルファンタジーIV コンプリートコレクション』](https://game.watch.impress.co.jp/docs/news/417727.html) です。

### 原文対照

フローティングバーの「原文対照」をオンにすると、元の画面はそのままに、訳文を独立した対照枠に表示します。原文と訳文を見比べるのに便利です。
> 対照枠は自由にドラッグ・拡大縮小でき、ブロックごとに閉じることもできます。

| 範囲選択 | 翻訳結果 |
|------|----------|
| ![リアルタイム翻訳-原文対照の範囲](docs/images/即時翻譯-原文對照0-前.png) | ![リアルタイム翻訳-原文対照の訳文](docs/images/即時翻譯-原文對照0-後.png) |

> 動画の出典：[millsage「everscape」](https://www.youtube.com/watch?v=nPv1dBYawZQ)

---

## ポップアップ翻訳
> ショートカットキー（既定 `Ctrl + C + C`：Ctrl を押したまま C を 2 回）で、どの画面からでも開けます。

テキストを選んでショートカットキーを押すと、そのまま読み込んで翻訳します。何も選んでいないときは、直接入力もできます。  
ほかのウィンドウに切り替えると閉じます。出したままにしたいときはピン留めしてください。

![ポップアップ翻訳](docs/images/選詞翻譯.png)

---

## 置換翻訳
> ショートカットキー（既定 `Ctrl + Alt + E`）。翻訳してもウィンドウは開きません。

テキストを選んでショートカットキーを押すと、訳文がそのまま貼り付けられて原文と置き換わります（文字を入力できる欄でのみ動作し、入力欄以外には貼り付けられません）。

![置換翻訳](docs/images/快速翻譯.png)

---

## テキスト翻訳

**入力するだけで翻訳**でき、翻訳元と翻訳先の言語はすぐ入れ替えられます。  
音声合成（TTS）を内蔵しており、原文と訳文のどちらも読み上げられます。

![テキスト翻訳のプレビュー](docs/images/翻譯視窗預覽_jp.png)

---

## 設定

![設定ページ](docs/images/設定頁_jp.png)

- **表示言語**：繁體中文 / 简体中文 / English / 日本語 / 한국어 / Русский。初回起動時は Windows の表示言語に従います
- **ショートカットキー**：すべての機能で変更でき、組み合わせのほか、単独のキー（F1 ~ F24、Pause、Scroll Lock）、2 回押し（Ctrl + Ctrl、Ctrl + C + C）、マウスの中ボタン／サイドボタン、ゲームパッドのボタンにも対応しています。**翻訳ウィンドウを開く**（既定 `Ctrl + Alt + W`）でいつでもメインウィンドウを呼び出せます
- **認識モデル**：別途ダウンロードする [認識言語](#認識言語ocr) と漫画縦書きモデルを管理します
- **翻訳サービス**：使用する翻訳サービスを選びます。DeepL、AI 翻訳 (ローカル)、OpenAI の設定もここで行います
- **モデルの保存場所**：ダウンロードした認識モデルと AI モデルを別のドライブに移せます。**詳細設定** にあります

> ログはお使いの PC にのみ保存され、自動で送信されることはありません。**詳細な情報を記録する** をオンにしたときの内容も、同じく PC の中に残るだけです。問題を報告するときは、設定ページの **診断情報を書き出す** と **アップロード** を押してください。

---

### 翻訳 API

**一般のサービス**：インストールしてすぐ使えます。登録や API キーは不要です。

- Google 翻訳 (標準)
- Google 翻訳 (Beta)
- Bing 翻訳
- Microsoft 翻訳 **（既定）**
- Youdao 翻訳
- Tencent 翻訳
- Yandex 翻訳

**カスタマイズできるサービス**：キーまたはサービスのアドレスを用意するか、モデルをダウンロードする必要があります（下の「動作環境」を参照）。

- DeepL
- AI 翻訳 (ローカル)
- OpenAI
  
**自動バックアップ**の仕組みがあります（**キャプチャ翻訳**・**リアルタイム翻訳**・**ポップアップ翻訳**・**置換翻訳** で働きます）。  
翻訳に失敗したり応答が遅かったりすると、まず同じサービスで再試行し、それでも翻訳できない場合にだけ使える別の翻訳サービスへ切り替わります。実際に使われたエンジンはツールバーに表示されます。
![バックアップ](docs/images/備援.png)

> **DeepL** と AI 系の翻訳サービスの利用中はバックアップに切り替わりません。

### AI 翻訳

AI モデルで翻訳します。それまでに訳した内容を参考にするため、続く字幕や会話でも人名・用語・口調がそろいます。

![AI 翻訳](docs/images/AI翻譯_jp.png)

- **AI 翻訳 (ローカル)**：OverTranslate に内蔵され、専用のグラフィックスカードで動作します。初回にモデルをダウンロードすればオフラインで翻訳でき、ほかのツールのインストールや API キーの取得は要りません。翻訳スタイルの指定や、独自の .gguf モデルの取り込みにも対応しています。
- **OpenAI**：OpenAI 互換 API に接続し、Ollama・LM Studio などのローカルツールや、OpenRouter などのクラウドサービスを使えます。モデルとプロンプトも自分で設定できます。ローカル環境の構築方法は [ローカル LLM 導入ガイド](docs/guides/OLLAMA_GUIDE.ja.md) を参照してください。
- **用語集**：指定した訳語を優先して使い、固有名詞の訳を統一します。

### 認識言語（OCR）

OCR はすべてお使いの PC 上で動き、画像が送信されることはありません。中国語・英語・日本語・ドイツ語・スペイン語・フランス語・イタリア語・ポルトガル語は内蔵されています。そのほかの言語は初めて選んだときにモデルをダウンロードするか確認され、あとから設定ページの **認識モデル** で管理できます。

| 認識言語 | モデル | 入手方法 |
|----------|--------|----------|
| 中国語（繁体字・簡体字）、英語、日本語、ドイツ語、スペイン語、フランス語、イタリア語、ポルトガル語 | `PP-OCRv6_small_rec` | 内蔵 |
| 韓国語 | `korean_PP-OCRv5_rec_mobile` | ダウンロード（約 14 MB） |
| ロシア語、ウクライナ語 | `cyrillic_PP-OCRv5_rec_mobile` | ダウンロード（約 8 MB） |
| タイ語 | `th_PP-OCRv5_rec_mobile` | ダウンロード（約 8 MB） |
| アラビア語 | `arabic_PP-OCRv5_rec_mobile` | ダウンロード（約 8 MB） |
| 日本語縦書き（漫画） | [comic-text-and-bubble-detector](https://huggingface.co/ogkalu/comic-text-and-bubble-detector)、[CRAFT](https://github.com/clovaai/CRAFT-pytorch)（MIT）、[manga-ocr-base-CPT-flex](https://huggingface.co/muscgab/manga-ocr-base-CPT-flex)（CC BY-NC-SA 4.0） | ダウンロード（約 342 MB） |

文字検出（PP-OCRv6_det_tiny）と方向分類（cls）のモデルはすべての言語で共通で、RapidOcrNet が ONNX で実行します。漫画縦書きの認識は既定でグラフィックスカードを使い（設定ページで CPU に切り替え可能）、それ以外の認識モデルはすべて CPU で動きます。

---

## 動作環境

- **OS**：Windows 10 / 11
- **ランタイム**：必要なものはインストーラーに含まれているため、.NET ランタイムを別途入れる必要はありません
- **漫画縦書きモデル**：グラフィックスカードと CPU のどちらでも動作します。CPU モードでは 1 ページあたり数秒かかりますが、専用のグラフィックスカードがないノート PC でも使えます。ただしシステムメモリの使用量は多くなります（約 1～1.8 GB、グラフィックスカード使用時の 2 倍程度）

次の翻訳サービスを使う場合は、別途用意が必要です。

- **DeepL**：[DeepL 公式サイト](https://www.deepl.com/pro-api) で API キーを取得してください
- **AI 翻訳 (ローカル)**：専用のグラフィックスカードが必要です。初回使用時に設定ページから必要なモデルと実行コンポーネントをダウンロードできます（モデルは約 2～15 GB）。独自の .gguf モデルの取り込みにも対応しています
- **OpenAI**：OpenAI API 互換のサービスをご自身で用意してください。Ollama・LM Studio などのローカル LLM でも、OpenRouter などのクラウドサービスでも使えます。ローカル LLM の構築方法は [ローカル LLM 導入ガイド](docs/guides/OLLAMA_GUIDE.ja.md) を参照してください

---

## ☕ プロジェクトを支援する

OverTranslate は無料で公開している Windows 向けの翻訳ツールです。  
このプロジェクトがお役に立ったなら、[Buy Me a Coffee](https://buymeacoffee.com/hon.lu) からコーヒーを一杯おごっていただけると、今後の開発と保守の励みになります。

<p align="center">
  <a href="https://github.com/Hon-Lu/github-statcards"><img src="https://raw.githubusercontent.com/Hon-Lu/github-statcards/main/cards/overtranslate-downloads-history.svg" alt="累計ダウンロード数と日次の増加" /></a>
</p>

---

## ライセンス

本プロジェクトは [MIT License](https://opensource.org/license/mit) の下で公開しています。  
自由に使用・改変・配布でき、商用利用も可能です。主な条件は、複製・配布する際に元の著作権表示と MIT ライセンスの条文を保持することです。  
全文は [LICENSE](LICENSE) をご覧ください。
