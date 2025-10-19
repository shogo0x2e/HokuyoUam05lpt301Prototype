# Hokuyo UAM-05LP-T301 プロトタイプクライアント

このリポジトリは、安全用 LIDAR「Hokuyo UAM-05LP-T301」から非安全用途向けにテレメトリデータを取得する .NET 9 コンソールアプリケーションです。TCP 上で提供される ASCII フレームプロトコルを実装し、PHY リセットや瞬断に対する自動リカバリ、CRC 検証、フレーム欠落監視などを備えています。

## リポジトリ構成

- `HokuyoUam05lpt301Prototype/`
  - `Program.cs` – CLI オプション付きのコンソールエントリポイント。
  - `UamClient.cs` – 自動再接続・VR00 キープアライブ・AR02 ストリーミング・厳格な CRC 検証を行うクライアント。
  - `UamCodec.cs` – ASCII ニブル変換と CRC-Kermit 実装。
  - `UamFrame.cs` – ヘッダー／サブヘッダー／ステータス／距離配列を保持するフレームモデル。
- `HokuyoUam05lpt301Prototype.slnx` – Visual Studio / VS Code 用ソリューション。
- `bin/`, `obj/` – ビルド成果物（バージョン管理対象外）。

## ビルドと実行

```bash
dotnet build HokuyoUam05lpt301Prototype/HokuyoUam05lpt301Prototype.csproj
dotnet run --project HokuyoUam05lpt301Prototype/HokuyoUam05lpt301Prototype.csproj

dotnet run --project HokuyoUam05lpt301Prototype/HokuyoUam05lpt301Prototype.csproj -- --ip=192.168.0.20 --frames=10 --sample=8
```

起動すると VR00 の返信（センサモデル、ファームウェア、シリアル）を 1 度だけ表示し、その後は AR02 の距離データをログ出力します。距離は先頭数点のみを表示し、`--sample=<n>` で点数を変更できます。`Enter` もしくは `Ctrl+C` で終了できます。

主なオプション:

- `--ip=<addr>` / `--port=<num>` – 接続先の IP/ポート
- `--frames=<n>` – 指定回数の AR02 フレームを受信したら終了
- `--sample=<n>` – 1 フレームで表示する距離点の数（デフォルト 5）
- `--duration=<sec>` – 指定秒数経過で自動終了
- `--verbose` – ASCII フレーム全体を送受信ログとして表示

### CRC 自己テスト

ベンダ仕様に記載されたサンプルと突き合わせるには、以下を実行します。

```bash
dotnet run --project HokuyoUam05lpt301Prototype/HokuyoUam05lpt301Prototype.csproj -- --crc-test
```

`Test 000EVR00 -> actual 0x3492, expected 0x3492` と表示されれば CRC 実装は仕様どおりです。

## プロトコル要点

```
STX (0x02)
Length (ASCII 4 桁)
Header (ASCII 2 桁)
SubHeader (ASCII 2 桁)
[Data (任意長 ASCII)
 Status (ASCII 2 桁) ※返信のみ]
CRC (ASCII 4 桁)
ETX (0x03)
```

- **Length** は Length フィールドから CRC 末尾までの ASCII 文字数を 16 進 ASCII 4 桁で表します。データなしのコマンドは `000E`、VR 返信は `007B` などになります。
- **CRC** は CRC-16/KERMIT（多項式 0x1021、初期値 0x0000、refin/refout=1、xorout=0x0000、バイトスワップ有り）です。STX/ETX は計算対象外。結果は 4bit ごとに `0-9→0x30`, `A-F→0x37` で ASCII 化します。仕様書の例: `000EVR00 → 3492`。
- **Status** はヘッダー直後の 2 文字で、`00` が成功、それ以外はエラーコードです（例: `37` は CRC エラー）。

受信側は常に CRC を再計算し、一致しないフレームは破棄します。AR 連続受信中に一定時間フレームが欠落すると `AR02` を再送し、それでも復旧しない場合は再接続します。

## ステータスコード（抜粋）

- `00` – 正常終了。
- `03` – ビジーなどで処理遅延（再試行で回復）。
- `36` – 要求拒否・パラメータ不正。
- `37` – CRC 不一致（Length や CRC 算出を要確認）。

詳細はベンダ資料を参照してください。

## 運用上のヒント

- Ethernet と USB/ UAM Project Designer は同時接続不可。UAM Project Designer を閉じてから Ethernet で接続すること。
- UAM は 1 計測周期（約 30 ms）あたり 1 コマンドしか処理できません。返信待ち無しで連投しないでください。
- 長時間非通信だと 10 秒ごとに PHY がリセットされます。クライアントは VR00 キープアライブと自動再接続で対応しています。
- 取得したデータは必ず CRC チェックを通してから利用してください。
- 新規変更の検証時は 10 分以上連続運転し、フレーム欠落率 < 1% を目標にします。
