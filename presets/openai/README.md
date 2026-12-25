# OpenAI 社群設定檔

社群清單目前收錄可免費使用的翻譯服務。

每個 JSON 檔案在 OverTranslate 的「從社群加入」清單中占一列。同一服務提供多個模型時，每個模型各放一份。使用者展開後可先查看實際傳送位址、模型、參數與提示詞，按「加入並使用」才會儲存到本機。

## 投稿

1. 在本目錄新增 `<id>.json`。檔名使用小寫英文字母、數字、點和連字號，最長 80 字，分隔符號不可相連或放在首尾。例如 [bilibili.index-translate-35b.json](bilibili.index-translate-35b.json)。
2. 以 UTF-8（無 BOM）撰寫。新檔的 `revision` 填 1。修改設定內容要增加修訂號，單獨調整清單順序則不必。更換服務網域請另建檔案。中繼資料只有 `revision`、`name`、`provider` 和 `documentation` 必填。檔名會自動成為 `id`。
3. 從倉庫根目錄執行下方的離線驗證，再提交 PR。請附上服務方文件、模型名稱、資料處理政策，以及最近一次用公開短句試譯的日期與結果。說明如何免費使用、是否需要註冊或自備 API Key，以及免費額度與用量限制。請勿上傳個人設定檔、憑證、翻譯紀錄或含私人內容的截圖。
4. 維護者應核對免費使用條件、實際網域、服務文件、提示詞和回應。整批模式請另測兩個以上的文字區塊，核對編號與譯文對應。免金鑰只表示呼叫時無須自備 API Key，可用性與限制依服務方公告。

```sh
dotnet run --project tools/OpenAiPresets -- presets/openai
```

可參考 [Bilibili 35B](bilibili.index-translate-35b.json)、[9B](bilibili.index-translate-9b.json) 和[服務方呼叫範例](https://github.com/bilibili/Index-Translate/blob/main/inference/llm/call_api.py)。以下最小範例沿用本機 Ollama，只展示欄位省略的行為。

```json
{
  "revision": 1,
  "name": "Ollama",
  "provider": "Ollama",
  "documentation": "https://docs.ollama.com/openai"
}
```

## 清單順序

可在 JSON 最外層選填 `order`，例如 `"order": 10`。數字越小越靠前，可填 0 至 2147483647 的整數。省略時排在有指定順序的項目之後。同值或都省略時，依完整檔名逐字排序。

建議以 10、20、30 間隔編號，日後要插入一筆只需填 15。新增、修改或移除 `order` 不必調高 `revision`。發布工具只用它排列清單，已加入 OT 的本機設定檔不受影響。

## 可選欄位與預設值

匯入時，OT 先建立一份全新的系統預設，再逐欄套用 JSON。未填欄位不會從使用中的設定檔、舊版共用連線或其他社群設定檔繼承。下表列出目前的系統預設值。若希望跟隨新版預設，直接省略欄位。

| 欄位 | 省略時的行為 | 可填內容 |
| --- | --- | --- |
| `model` | OT 推薦的本機模型 | 服務方使用的模型識別碼，最長 256 字 |
| `connection.endpoint` | 本機 `http://localhost:11434/v1` | 公開 HTTPS 服務的基底網址或完整 `/chat/completions` 位址 |
| `connection.auth` | `none` | `none` 免金鑰，`user` 由使用者在 OT 輸入自己的金鑰，須同時提供端點 |
| `connection.timeoutSeconds` | 60 秒 | 10 到 300 的整數 |
| `parameters.temperature` | 傳送 0.7 | 0 到 2 或 `null` |
| `parameters.topP` | 傳送 0.6 | 0 到 1 或 `null` |
| `parameters.seed` | 傳送 42 | 0 到 2147483647 的整數或 `null` |
| `parameters.thinkingOff` | `false` | `true` 時傳送 `reasoning_effort` 為 `none` |
| `mode` | `segment` 標準模式 | `segment` 逐段翻譯，`batch` 合併多段翻譯 |
| `prompt` | 隨介面語言及模式套用 OT 預設提示詞 | `{"kind":"default"}` 或 `{"kind":"custom","text":"…"}` |

**數字 0 會照常送出。** 只有三個取樣參數支援 `null`，意思是完全省略該參數。例如下列片段會送出 `temperature: 0`、沿用預設的 `seed`，略過 `top_p`。

```json
{
  "parameters": {
    "temperature": 0,
    "topP": null
  }
}
```

自訂提示詞最多 200 行、16 KiB。可使用 `{source_name}`、`{source_code}`、`{target_name}`、`{target_code}`、`{context}` 和 `{text}`。自動偵測來源時，來源名稱和代碼會留空。省略 `{context}` 就不附先前翻譯，省略 `{text}` 會將原文附在尾端。以下是標準模式的片段。

```json
{
  "mode": "segment",
  "prompt": {
    "kind": "custom",
    "text": "請譯成{target_name}，只輸出譯文。\n{context}\n{text}"
  }
}
```

## 安全與發布

- 名稱上限 40 字，服務提供者上限 80 字。文件和指定端點僅接受標準連接埠的公開 HTTPS 網域，網址上限 1024 字，禁止內嵌帳密、查詢參數、片段、本機與 IP 位址。需要連到自訂本機服務時，請用「手動新增」。
- 請勿寫入 API Key、自訂標頭、指令碼或私密資訊。驗證器會拒絕未知欄位、重複鍵、重複 ID 和部分常見的憑證格式。仍須人工檢查全部內容。
- CI 使用與 OT 相同的格式驗證器，離線執行，不呼叫投稿的模型。清單上限 100 筆、1 MiB。合併到 `main` 後，Pages 會在部署目錄產生 [catalog.v1.json](https://hon-lu.github.io/OverTranslate/presets/openai/catalog.v1.json)。不需手動維護索引，也不需將產出的清單提交至倉庫。
- OT 在開啟社群清單或按重新整理時才向 Pages 讀取。更新失敗時會標示上次驗證成功的時間。預覽不會向模型發送請求。已加入的本機副本可獨立使用，清單更新或下架都不會自動替換或刪除副本。
