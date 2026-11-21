# MotoRecoSync

MotoReco ロガー（MotoRecoPico）で記録して motoreco.jp に送った**自分の走行**を、Windows PC に取り込むアプリです。

- Pico の記録（.dat）と、スマホアプリの走行データを、元のまま PC のフォルダーに保存します。
- 2 回目からは新しい走行だけを取ってきます。PC にあるファイルは、消したり上書きしたりしません。
- 取り込みは「読むだけ」です。このアプリが motoreco.jp のデータを書き換えたり消したりすることはできません。
- Python や .NET を入れる必要はありません。

## 入れ方

1. [Releases](https://github.com/SchwarzeLanzenreiter/MotoRecoSync/releases) から、いちばん新しい `MotoRecoSync-…-win-x64.zip` をダウンロードします。（準備中。最初の版はまだ公開していません）
2. zip を右クリック →「すべて展開」で、好きな場所（例：`C:\Users\あなた\MotoRecoSync`）に展開します。
3. 展開した中の `MotoRecoSync.exe` をダブルクリックして起動します。

初めて起動すると「Windows によって PC が保護されました」と出ることがあります。そのときは「**詳細情報**」→「**実行**」を押してください。（このアプリは Microsoft Store を通していないため、最初の 1 回だけ出ます。）

アンインストールは、展開したフォルダーを消すだけです。先に「ログアウト」を押しておくと、motoreco.jp 側のログインも取り消されます。

## 使い方

1. 「**ログイン**」を押すと、ふだん使っているブラウザーが開きます。motoreco.jp と同じ Google アカウントでログインし、「ログインできました」と出たらアプリに戻ります。
2. 「**今すぐ同期**」を押します。何本中何本取り込んだか、何 MB かが出ます。途中で「中止」しても、取り込み済みのものは残り、次回は続きから取り込みます。
3. 「**フォルダを開く**」で、取り込んだファイルを見られます。保存先は「変更…」で変えられます（初めは「ドキュメント\MotoReco」）。
4. 「Windows の起動時に同期する」にチェックを入れると、Windows にログインするたびに自動で同期します（初めはオフ）。

## 保存されるフォルダーの形

```
MotoReco\
  <Pico の名前>\<年>\<月日>\<ログ名>.dat        Pico の記録（例：GSA\2026\1109\20261109_091500.dat）
  phone\<年>\<月日>\<走行ID>\                    スマホアプリの走行（meta.json と、スマホのファイル）
  .motorecosync\state.json                      どこまで取り込んだか、各ファイルの SHA-256（ログインの情報は入っていません）
```

- 日は日本時間で、**午前 4 時から翌日の午前 4 時まで**を 1 日とします（motoreco.jp の日ごとの表示と同じです。深夜 2 時の走行は前の日に入ります）。
- 同じ名前のファイルがすでにあって中身が違うときは、上書きせずに `20261109_091500 (2).dat` のように番号をつけて保存します。同じ中身なら何もしません。
- 取り込んだ .dat は、サーバーが持っている CRC32・ファイルの SHA-256 と照合して、合わないものは保存しません（もう一度試します）。
- スマホの `meta.json` は、サーバーが整形し直したもの（中身は同じで、空白がない）です。
- motoreco.jp の「ごみ箱」に入れた走行は取り込みません。

## ログイン情報について

ログイン後にサーバーから受け取る鍵（トークン）は、この Windows ユーザーだけが開ける形（DPAPI）で `%LOCALAPPDATA%\MotoRecoSync` に保存します。この鍵は読み取り専用で、motoreco.jp の「アプリのトークン」の一覧に「MotoRecoSync（PC の名前）」と出て、いつでも取り消せます。

## 新しい版

起動したとき、GitHub の最新の Release を見て、新しい版があれば知らせるだけです。ダウンロードも更新も自動ではしません（ページを開くだけ）。

## 開発者向け

- C# / .NET 8。`src/MotoRecoSync.Core`（API・同期・復号・ログイン）、`src/MotoRecoSync`（WPF の画面）、`src/MotoRecoSync.Tests`（xUnit）。
- 試験：`dotnet test`（偽のサーバーで。サーバー側の Python エンコーダーが作った試験データを使います。`tools/gen_fixtures.py`）。
- ローカルのサーバーとの通し試験：MotoRecoCloud の `npm run dev`（`DEV_LOGIN=1`）に `tools/e2e_prepare.py` で走行を載せ、`MOTORECOSYNC_E2E_SERVER` と `MOTORECOSYNC_E2E_SRC` を設定して `dotnet test --filter E2ETests`。
- 別のサーバーに向ける：`MotoRecoSync.exe --server https://…`（`http` は 127.0.0.1 だけ）、ローカルの試験用ログインは `--dev-login <名前>`、起動してすぐ同期は `--autostart`。
- 配布用の作り方：
  ```
  dotnet publish src/MotoRecoSync -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish/win-x64
  ```
- 変更の記録は [docs/change-history.md](docs/change-history.md)、設計は [docs/design.md](docs/design.md)。
