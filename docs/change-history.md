# 変更履歴

| 日付 | 版／コミット | 変更内容 | 理由 | 決めた人 |
|---|---|---|---|---|
| 2026-11-21 | （最初のコミット） | リポジトリのひな形（README、.gitignore、変更履歴） | 一般の利用者が自分の走行を PC に取り込む Windows アプリを作る。C#、GitHub から配布、Microsoft Store は使わない、名前は仮に MotoRecoSync | Schwarze（方針）／Claude（作業） |
| 2026-11-21 | （このコミット。ハッシュは次のコミットで補う） | MotoRecoSync.Core と試験：can チャンクの復号（サーバーの codec.py と同じ形式、バイト単位で .dat に戻す）、CRC32、API クライアント（https のみ・127.0.0.1 だけ http）、PC ログイン（PKCE・127.0.0.1 の一時リスナー・読むだけのトークン以外は取り消して拒否）、同期（`<Pico名>\<年>\<月日>\<ログ名>.dat`、`phone\<年>\<月日>\<ride_id>\`、日は日本時間 04:00 区切り、一時ファイル→名前変更、上書きしない・同名別内容は `(2)`、SHA-256・CRC32・件数の照合、失敗は位置を進めない）、状態 `.motorecosync\state.json`、更新の知らせの判定。xUnit 71 件（偽サーバー、サーバーの Python エンコーダーが作った試験データ） | 一般の利用者が motoreco.jp の自分の走行を PC に取り込む。サーバー側は MotoRecoCloud desktop-sync 02de7ba | Schwarze（方針）／Claude（実装） |
