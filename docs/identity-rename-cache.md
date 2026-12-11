# 改名・同一ボリューム内移動の識別キャッシュ

内容SHA-256と既存の保存キーは変更しない。チャプター、サムネイル、動画別音量設定が使う
ChapterFileIdentityのキャッシュを、ファイルID・サイズ・作成日時・更新日時で検索する。
ChangeTimeは検証用に残し、変わっている場合はNTFSのUSN履歴を確認する。

- 保存時点から改名とclose以外の理由がない場合のみ、既存ハッシュを再利用する。
- 内容変更、サイズ変更、更新日時を戻した書き換えは再計算する。
- 履歴ID不一致・履歴消失・API非対応・読み取り失敗の場合も再計算する。
- 履歴走査は64KiB単位で最大128回。50ms経過後は次の読み取りを行わない。
  個々のOSのI/O呼び出しに対する時間制限ではない。
- 通常権限でボリュームのルートディレクトリを開き、FSCTL_QUERY_USN_JOURNALと
  FSCTL_READ_UNPRIVILEGED_USN_JOURNALを使用する。ファイルとルートのボリュームIDも照合する。
- キャッシュが有効なら、別動画の全体ハッシュ用セマフォを待たずに復元する。
- コピー・別ボリュームへの移動は別ファイルIDなので、初回は全体ハッシュが必要。

旧キャッシュはChangeTimeを含め完全一致する場合に引き続き読める。その際に新形式へ保存し直す。
旧キャッシュ作成後にすでに改名した動画は、USNの開始位置が保存されていないため一度再計算する。
動画の内容、チャプターJSON、サムネイル、音声設定の保存形式は変えない。

2026-12-12、このPCの一時ファイル256MiBで、初回識別380.36ms、改名後のキャッシュ取得21.69ms、
再度改名後のResolveAsyncが6.85msだった。1回の測定であり、実動画再生との並行実行や他ドライブの性能を保証しない。

参照: [USN要求の構造](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-read_usn_journal_data_v0)、
[履歴IDと履歴消失](https://learn.microsoft.com/en-us/windows/win32/fileio/using-the-change-journal-identifier)。
