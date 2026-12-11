# MultiTrackPlayer

マルチトラック音声対応の Windows 動画プレイヤー。複数の音声トラックを同時再生し、トラックごとに音量を個別調整できる。

## 主な機能

- **マルチトラック音声再生**: 複数の音声トラックを同時にデコード・再生し、トラックごとに音量を個別制御（ミキサーウィンドウ）
- **小さい音声の増幅**: マスター・トラック個別の音量をそれぞれ最大1000%に調整可能。動画を開くたびに100%へ戻る。マスターミュート中の切替ではミュートを維持する
  音量スライダーは中央が100%、右端が1000%。0〜100%には左半分を割り当て、通常音量を調整しやすくしている。
- **ハードウェアデコード**: FFmpeg（D3D11VA）によるハードウェアアクセラレーテッドな映像デコード。AV1 など既定デコーダがソフトウェアのコーデックは、D3D11VA 対応の内蔵デコーダを自動選択してハードウェア経路に載せる
- **GPU ゼロコピー描画**: ハードウェアデコード出力の D3D11 テクスチャを CPU 転送せず、専用スレッドが映像子ウィンドウのスワップチェーンへ vsync で直接提示する（フレーム間引きを抑制）。ソフトウェアデコード時は D3DImage / WriteableBitmap 経路へ自動フォールバックする
- **audio-master クロック同期**: 音声出力位置を基準に映像フレームを同期する再生クロック
- **シークバーサムネイルプレビュー**: シークバーホバー時に該当位置のサムネイルを表示
  キャッシュも動画の内容キーで共有し、識別完了後は改名・移動・コピー後に再利用する。
- **チャプター機能**: チャプターの作成・編集・永続化
  内容識別の完了後は、同じ動画を改名・移動・コピーしてもユーザーチャプターを引き継ぐ。
  既存分は元の場所で開くと自動移行し、移動済みの分はチャプターウィンドウの「保存済みチャプターを取り込む」から追加できる。
- **プレイリスト**: 複数ファイルの連続再生
- **コマ送り・先頭/末尾ジャンプ**: 一時停止中の 1 フレーム単位の前送り・後送り、Home/End での先頭・末尾シーク
- **キーバインドのカスタマイズ**: ショートカットキーの設定・確認
- **デバッグウィンドウ**: 再生パイプラインの内部状態確認用
- **タイトル・チャプター・操作メッセージの分離**: 左上にタイトル、現在のチャプター、操作結果を別段で表示。全画面ではシークバーと同時にタイトルとチャプターを再表示する。最初のチャプターより前は「冒頭」、チャプターのない動画ではその段を表示しない
- **映像のマウス操作**: ダブルクリックで全画面切替、Ctrl＋ホイールでカーソル基準の拡大・縮小、拡大中の左ドラッグで移動。Ctrl＋0で倍率と位置を戻す

## 動作環境

- Windows 10 / 11 (x64)
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)（ソースからビルドする場合は SDK が必要）

## 技術スタック

| 領域 | 使用技術 |
|------|----------|
| UI | WPF (.NET 10), [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) |
| 映像デコード | [Sdcb.FFmpeg](https://github.com/sdcb/Sdcb.FFmpeg)（D3D11VA ハードウェアデコード対応） |
| GPU 描画 | [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows)（Direct3D11 / D3D9 / DXGI）によるスワップチェーン提示・D3DImage ブリッジ |
| 音声再生 | [NAudio](https://github.com/naudio/NAudio)（WASAPI） |
| テスト | xUnit |

## プロジェクト構成

```
src/
├── MultiTrackPlayer.Core/    モデル・インターフェース（依存なし。ViewModel・エンジンから切り出した純ロジックを含む）
│   ├── Models/AudioVolume.cs マスター・トラック音量の上限・既定値・増幅率の検証
│   ├── Models/AudioBalance.cs 区間抽出計画・無音ゲート付き音量計測・一回限りの音量配分
│   ├── Models/VideoViewport.cs カーソル基準ズームとドラッグの共通表示範囲
│   ├── Models/VideoAudioSettingsStore.cs 内容キーのトラック音量・ミュート保存と識別中の編集保護
│   ├── Models/VideoAudioSettingsSession.cs フォルダ既定・保存値・識別中の操作の合成
│   ├── Models/ChapterContentStore.cs 内容キーの保存・競合検出・取り込み候補
│   ├── Models/ChapterPlaybackState.cs 再生位置のチャプター判定と「冒頭」の表示
│   ├── Models/ChapterPersistenceSession.cs 識別中の編集と保存先切替
│   ├── Models/ChapterLegacyDiscovery.cs ログから旧パス保存キーを照合
│   └── Models/LegacyChapterWriter.cs 旧形式のリビジョン照合とセッション別退避
├── MultiTrackPlayer.Engine/  FFmpeg デコード・NAudio ミキサー・GPU 描画（unsafe コード有）
│   ├── Decoding/             映像/音声デコーダ（VideoDecoder は D3D11VA 対応デコーダを優先選択）
│   ├── Pipeline/             ffplay 型スレッド分離パイプライン（Demux/Decode スレッド + 有界キュー）と
│   │                         映像書き込み戦略（GpuFrameSink / CpuFrameSink）
│   ├── Rendering/            GPU描画（デコード/色変換用と表示用のD3D11デバイス分離・GpuSharedFence同期・
│   │                         スワップチェーンのvsync提示・FrameWaitPolicyのタイムアウト判定）
│   │                         HdrToneMapper / HdrFrameConverter / HdrGpuToneMapper（PQ/BT.2020のSDR変換とHDR10出力）
│   │                         GpuShaderCompiler / GpuVideoViewportRenderer（共通シェーダーコンパイル・GPUでの映像拡大）
│   ├── Video/                映像フレームリング（GPU/CPU）・SlotSequencer・due選択・VideoCatchUpPolicyの遅延回復判定
│   ├── Sync/                 audio-master 再生クロック・シーク後のプリロール待ち合わせ
│   ├── Audio/                マルチトラックミキサー・トラック状態
│   │                         AudioBalanceAnalyzer.cs（再生と独立した音量解析）
│   │                         VideoAudioSettingsPersistence.cs（動画別音声設定の識別と保存・復元）
│   ├── Thumbnails/           シークバー用サムネイル生成・キャッシュ
│   ├── Utilities/            ハードウェアデバイス生成等のユーティリティ
│   │                         ChapterFileIdentity.cs（SHA-256とファイルIDキャッシュ）、ChapterIdentityJob.cs（非同期識別）、FileChangeJournal.cs（改名時のUSN履歴照合）
│   └── Diagnostics/          診断ログ（DiagnosticLogQueue.csの有界FIFOと専用スレッドで書き込み）・滞留検出（音声・映像の停止を経過時間で検出）・映像のずれの検出（再生クロックとのずれが続くと記録）
└── MultiTrackPlayer.UI/       WPF アプリ・MVVM ViewModel・XAML ビュー
    ├── Controls/              シークバー等のカスタムコントロール
    ├── Rendering/             D3DImage ブリッジ・映像子ウィンドウ（HwndHost）
    ├── ViewModels/            MVVM ViewModel
    │                         MainViewModel.AudioBalance.cs（一回限りの自動音量調整と競合防止）
    ├── Converters/VolumeSliderConverter.cs 音量とスライダー位置の相互変換
    ├── Interop/FileOpenActivation.cs 外部ファイル起動時の復元・前面化・入力フォーカス
    ├── Windows/               ミキサー・プレイリスト・チャプター・ショートカット・デバッグ・透過オーバーレイ各ウィンドウ
    │                         ChapterImportWindow.cs（保存済みチャプターの選択・プレビュー）
    ├── Diagnostics/           UI スレッドの応答遅れの検出（長引くと診断ログへ記録）
    └── Settings/              アプリ設定・キーバインド設定

tests/
└── MultiTrackPlayer.Tests/    xUnit（純ロジックとFFmpeg統合テスト。Integrationには別D3D11デバイス間の共有映像同期・読み戻し検証を含む）
    ├── Audio/MultiTrackMixerVolumeTests.cs 増幅・上限・PCM範囲・音量復帰の検証
    ├── Audio/VolumeSliderScaleTests.cs 音量スライダーの尺度・相互変換の検証
    ├── Audio/AudioBalanceTests.cs 音量推定・ゲイン制限・混合ヘッドルーム・抽出範囲の検証
    ├── Integration/AudioBalanceAnalyzerTests.cs 複数音声・区間シーク・キャンセル・再解析の検証
    ├── Chapters/ChapterContentPersistenceTests.cs 内容識別・移行・編集競合・旧データ保全の検証
    ├── Thumbnails/ThumbnailContentCacheTests.cs サムネイル内容キー・旧キャッシュ移行・破損検出
    └── Integration/ThumbnailIdentityTests.cs 旧画像を別動画へ内容登録しないことの検証
```

## ビルド

```bash
dotnet build
```

Release ビルド:

```bash
dotnet build -c Release
```

## 実行

```bash
dotnet run --project src/MultiTrackPlayer.UI
```

## テスト

```bash
dotnet test tests/MultiTrackPlayer.Tests/MultiTrackPlayer.Tests.csproj
```

## 発行（配布用 exe 作成）

ローカルで発行物を確認する場合:

```bash
dotnet publish src/MultiTrackPlayer.UI/MultiTrackPlayer.UI.csproj -c Release -o publish
```

FFmpeg のネイティブ DLL（`avcodec-60.dll` 等）や NAudio・CommunityToolkit.Mvvm・Vortice の依存 DLL が必要なため、`publish/` フォルダ一式を配布する形式になっている（single-file 化は未対応）。

### GitHub Actions によるリリース

`v` から始まるタグを push すると、GitHub Actions（`.github/workflows/release.yml`）が自動的にビルド・zip 化・GitHub Release への公開まで行う。

```bash
git tag -a v1.0.0 -m "v1.0.0"
git push origin v1.0.0
```

## 設定ファイルの保存先

| 内容 | パス |
|------|------|
| チャプター | `%APPDATA%\MultiTrackPlayer\chapters\sha256-{内容ハッシュ}.json`（旧パスMD5のJSONも保持） |
| サムネイル | `%APPDATA%\MultiTrackPlayer\thumbnails\sha256-{内容ハッシュ}.jpg` と `.json` |
| キーバインド | `%APPDATA%\MultiTrackPlayer\keybindings.json` |

## 既知の制約

- ファイルオープン（`avformat_open_input` / `avformat_find_stream_info`）は UI スレッドで同期実行される。3-4GB 級のファイルでは数百ms かかる場合がある（非同期化は未対応）。
- AV1 等のハードウェアデコードは GPU・ドライバ・FFmpeg ビルドの D3D11VA 対応に依存する。対応しない環境では自動的にソフトウェアデコード（CPU 描画経路）へフォールバックする。
