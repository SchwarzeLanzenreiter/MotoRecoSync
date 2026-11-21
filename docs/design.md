# 設計

設計書（案）：https://claude.ai/artifact/XCdKTgAj6m3cpEPwRTHkXp ／ オーナー Schwarze が 2026-11-21 に「設計はOK」。以下は実装した要点。

## 全体

- 一般のロガー購入者が、motoreco.jp にある「自分の走行」を自分の Windows PC に取り込む。取り込みは読むだけ。
- サーバー（MotoRecoCloud、ブランチ desktop-sync）：`/auth/desktop/start`（Google）・`/auth/desktop/dev`（ローカル試験用）、scope `read` のトークン（GET / HEAD 以外は 403）、`GET /v1/sync` を本人のトークンでも（本人の Pico の完成した走行、`device_name` つき）。スマホの走行は今までの `/v1/sync/packages`。
- アプリ（C# / .NET 8、WPF、日本語）。Core（net8.0）と画面（net8.0-windows）と試験（xUnit）。win-x64 self-contained の単一 exe を GitHub Releases の zip で配る。Microsoft Store は使わない。

## ログイン

PKCE（S256）+ 127.0.0.1 の空き番号（49152〜65535）に一時リスナーを開き、既定のブラウザーで `/auth/desktop/start`。戻り先は `http://127.0.0.1:<番号>/callback` ちょうど（サーバー側でも厳密に確かめ、番号に結びつけ、`/auth/app/token` で一致を確かめる）。state が違う・code が無い要求は無視して待つ。5 分で諦める。返ってきたトークンが `scope: "read"` でなければ、保存せずに取り消して失敗にする。トークンは DPAPI（CurrentUser）で `%LOCALAPPDATA%\MotoRecoSync\token-<サーバーの印>.bin`。ログアウトは `DELETE /auth/app/token`。

## 同期

1. `GET /v1/sync`（Pico の走行）と `GET /v1/sync/packages`（スマホの走行）を、続きの印から最後まで読んで件数と大きさを出す。
2. Pico の走行：`/v1/rides/<ride>/can/<n>` の各チャンクを、サーバーの `X-Content-SHA256` と照合 → 展開 → 復号（`CanChunk`、サーバーの codec.py と同じ形式）→ 一時ファイルへ。最後に総レコード数と CRC32 を照合し、合えば `<Pico名>\<年>\<月日>\<ログ名>.dat` へ名前変更。
3. スマホの走行：`meta.json` とサーバーの一覧にある各ファイルを、一覧の SHA-256 と照合して `phone\<年>\<月日>\<ride_id>\` へ。パスは `Layout.SafeRelPath` で確かめる（`..`・絶対パス・`\`・`:` は拒否）。
4. 日は日本時間の 04:00 区切り（`days.js` と同じ）。.dat はログ名の時刻、スマホの走行は started_at。
5. 手元のファイルは消さない・上書きしない。同名で中身違いは `名前 (2).拡張子`、同じ中身（SHA-256）なら何もしない。ごみ箱・削除済みはサーバーが返さない。
6. 失敗した走行は続きの印をそこで止め、次回もう一度。成功済みは state の ride / package の記録で飛ばす。state が壊れていても、同じ中身のファイルは SHA-256 で見分けて重ねて作らない。別のサーバーに向けたときは続きの印と記録を捨てる（ファイルは残す）。
7. 同じフォルダーで同時に 2 つは動かさない（ロックファイル）。

## 状態（`.motorecosync\state.json`）

サーバーの住所、Pico の走行・スマホの走行それぞれの続きの印、走行ごとの保存先・SHA-256・大きさ・日、Pico ごとのフォルダー名（最初に決めて変えない。同名の別 Pico には末尾に ID の下 4 桁）。トークンは入れない。

## 決めたこと（実装で決めたもの）

- 保存先の「月日」は `MMdd`（例：`1109`）。
- Pico の名前が Windows で使えない文字を含むときは `_` に置き換える（`GSA テスト/1` → `GSA テスト_1`）。
- `meta.json` はサーバーが整形し直して持っているので、スマホの元のバイト列とは空白が違う（中身は同じ）。
- 更新の知らせは GitHub の `releases/latest` を見るだけ。自分のリポジトリのページ以外は開かない。
