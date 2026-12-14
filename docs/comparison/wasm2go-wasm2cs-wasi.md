# wasm2go と wasm2cs の WASI 対比

WASI の実装（wasm2go が生成コードと一緒に出す `WasiStubs`、wasm2cs の `Wasm2Cs.Wasi`）を比べた表です。基準の版と記号は [README](README.md) にあります。変換器そのものの対比は [機能](wasm2go-wasm2cs-features.md) と [実装](wasm2go-wasm2cs-implementation.md) を参照してください。

## 範囲

| ABI | 内容 | wasm2go | wasm2cs |
| --- | --- | --- | --- |
| `wasi_snapshot_preview1` | WASI preview1 の 46 関数。wasi-sdk などの標準の wasi-libc が使う | ✅ 全関数 | ✅ 全関数 |
| `wasi.thread-spawn` | wasi-threads。`wasm32-wasip1-threads` の pthreads が使う | ✅ ゴルーチン | ✅ .NET のスレッド |
| `wasip1_posix_extension` | wasm2go 独自の POSIX 拡張 ABI（84 関数。うち 9 関数は `wasi_snapshot_preview1` からも import できる）。この ABI で作った libc のゲストだけが使う | ✅ | 🟡 73 関数（下の「POSIX 拡張」）。`--wasi` が `WasiPosixImports` を出す |
| memory64 のゲスト | 引数をすべて i64 に広げた WASI（各関数の `*64` 版）。ポインタと `__wasi_size_t` は 8 バイト | ✅ | ✅ `fd_write64` などの `*64` 版。iovec は 16 バイト、prestat の名前の長さは 8 バイト目から |

## preview1 の関数

wasm2go はすべて ✅ です。wasm2cs の列と、挙動の違いを書きます。

| 関数 | wasm2cs | 備考（wasm2cs の挙動と wasm2go との違い） |
| --- | --- | --- |
| `args_get` / `args_sizes_get` | ✅ | `WasiConfig.Args`。既定はなし |
| `environ_get` / `environ_sizes_get` | ✅ | `WasiConfig.Environment`。既定はなし |
| `clock_res_get` | ✅ | 4 つの clock とも 100 ns |
| `clock_time_get` | ✅ | REALTIME は `TimeProvider.GetUtcNow`。MONOTONIC と CPU time は `WasiPreview1` の生成からの経過。wasm2go は CPU time に `Process` を使い、MONOTONIC を `MonotonicClock` で差し替えられる |
| `fd_advise` | ✅ | 何もしない（引数の検査のみ） |
| `fd_allocate` | ✅ | ファイルを伸ばす |
| `fd_close` | ✅ | |
| `fd_datasync` / `fd_sync` | ✅ | ファイルは `Sync`、stdout/stderr は `Flush` |
| `fd_fdstat_get` | ✅ | |
| `fd_fdstat_set_flags` | ✅ | `APPEND` と `NONBLOCK`（ソケット）が効く |
| `fd_fdstat_set_rights` | ✅ | 権利を減らすことだけ許す。権利による操作の制限はしない（wasm2go も同じ） |
| `fd_filestat_get` | ✅ | ホスト FS は Linux ではホストの inode、デバイス、リンク数（`statx`）。他の OS では inode はパスのハッシュ |
| `fd_filestat_set_size` | ✅ | |
| `fd_filestat_set_times` | ✅ | stdio には何もしない |
| `fd_pread` / `fd_pwrite` | ✅ | |
| `fd_prestat_get` / `fd_prestat_dir_name` | ✅ | `WasiConfig.Preopens`。既定はなし |
| `fd_read` / `fd_write` | ✅ | ファイル、stdio、ソケット |
| `fd_readdir` | ✅ | `.` と `..` の後に名前順。cookie は位置 |
| `fd_renumber` | ✅ | 両方の fd が開いていること（wasmtime と同じ） |
| `fd_seek` / `fd_tell` | ✅ | |
| `path_create_directory` | ✅ | |
| `path_filestat_get` / `path_filestat_set_times` | ✅ | |
| `path_link` | ✅ | `MemoryFileSystem` と Linux の `HostFileSystem`（`linkat`）。他の OS の `HostFileSystem` は `ENOTSUP`（.NET にハードリンクの API がない） |
| `path_open` | ✅ | `O_CREAT`/`O_EXCL`/`O_TRUNC`/`O_DIRECTORY`、`APPEND`、リンクを辿らない指定 |
| `path_readlink` / `path_symlink` | ✅ | 絶対パスを指すリンクは辿らない（`ENOTCAPABLE`） |
| `path_remove_directory` / `path_unlink_file` / `path_rename` | ✅ | |
| `poll_oneoff` | ✅ | clock（相対・絶対）と fd。stdin はデータか EOF が来るまで、ソケットはホストのソケットの状態で待つ。時計の待ちは早く終わらない。wasm2go はシグナルで `EINTR` になる |
| `proc_exit` | ✅ | `WasiExitException`。`Run` が終了コードにする |
| `proc_raise` | ✅ | ゲストが POSIX 拡張でハンドラを登録していれば保留にして通知する。それ以外は既定の動作: 無視されるシグナル（SIGCHLD など）と停止系は何もしない。他は `WasiSignalException` で終了（`Run` は 128 + シグナル番号） |
| `sched_yield` | ✅ | |
| `random_get` | ✅ | 既定は暗号学的乱数。`WasiConfig.Random` で再現可能にできる |
| `sock_accept` / `sock_recv` / `sock_send` / `sock_shutdown` | ✅ | `WasiConfig.Sockets` で渡したソケットとそこで accept した接続。既定はなし。wasm2go はソケットを POSIX 拡張で作り、`NetAccess` などのフックで許可する |

## 設定とホストアクセス

どちらも既定ではホストのものを何も渡しません。

| 項目 | wasm2go（`WASIConfig`） | wasm2cs（`WasiConfig`） |
| --- | --- | --- |
| 引数、環境変数 | `Args`、`Env` | `Args`、`Environment` |
| 標準入出力 | `Stdin`、`Stdout`、`Stderr` | 同じ（`Stream`） |
| ホストのものを一式 | `HostWASIConfig()` | `WasiConfig.FromHost(args, preopens...)` |
| ファイルシステム | `FS`（`HostFS(root)`、`NewMemFS`、ポリシーでの包み） | `Preopens`（`HostFileSystem`、`MemoryFileSystem`、独自の `IWasiFileSystem`）。複数のディレクトリを別名で preopen できる |
| ネットワーク | `NetAccess`、`Dial`、`Listen`、`Resolve`（nil は拒否） | `Sockets`（ホストが開いたソケットを渡す）。POSIX 拡張でゲストが作るソケットは `AllowConnect`、`AllowListen`、`AllowResolve`（null は拒否） |
| 子プロセス | `Exec` | `AllowCommand`（null は拒否） |
| 時計 | `MonotonicClock` | `TimeProvider`（REALTIME、MONOTONIC、待ち） |
| 乱数 | ― | `Random` |
| プロセスの属性、シグナル、fork、ユーザー DB など | `Process`、`ProcessChanges`、`Signals`、`Fork`、`Users`、`System`、`Services`、`Syslog`、`Numbering` | `Identity`（pid、uid など。既定は pid 1、uid 0）、`Users`、`System`（`WasiSystem.Host()`）、`Syslog`、`TimeZone`（既定 UTC）。いずれも既定ではホストのものを渡さない。`ProcessChanges`、`Fork`、`Services`、`Numbering` はなし |
| ホストのエラーの通知 | `Errors` | ― |
| 一部だけ差し替える | 自前の実装を `NewWithWASI` に渡す | `WasiPreview1` を継承して `virtual` の関数を上書きする |

## 実装

| 項目 | wasm2go | wasm2cs |
| --- | --- | --- |
| 置き場所 | import した関数の実装を生成コードと一緒に出す（`wasip1_native_*.go`、OS ごとのビルド制約） | 変換と無関係のライブラリ `Wasm2Cs.Wasi`。`--wasi` は生成 interface を実装する `WasiImports` / `WasiThreadsImports` だけを出す |
| 生成コードの依存 | Go の標準ライブラリのみ | `--wasi` を付けたときだけ `Wasm2Cs.Wasi` に依存 |
| ホスト FS の閉じ込め | `os.Root`（openat 系。途中でリンクに差し替えられても外に出ない） | `WasiPreview1` がパスとリンクを 1 段ずつ解決して root の外を拒否する。そのうえで Linux（x64、arm64）では root の記述子を持ち、`openat(O_NOFOLLOW)` で 1 段ずつ辿って `*at` 系の呼び出しで操作するので、途中をリンクに差し替えられても外に出ない（`HostFileSystem.DescriptorRelative`）。他の OS は完全なパスで渡すため、解決と操作の間の差し替えには弱い |
| stdin の poll | OS の poll | 最初に poll されたときから別スレッドで先読みし、データか EOF の有無で判定 |
| wasi-threads | スレッドごとにモジュールを複製し、ゴルーチンで `wasi_thread_start` | スレッドごとに新しいインスタンス（共有メモリは呼び出し元と同じものを使う）を作り、.NET のスレッド（既定 8 MiB のスタック）で `wasi_thread_start`。どれかのスレッドの `exit`、シグナル、trap でゲスト全体を終える。`Run` はすぐ返り、他のスレッドは次の WASI 呼び出しで終わる |
| 終了の伝え方 | `WasiExitError`、`WasiSignalError` の panic | `WasiExitException`、`WasiSignalException`。`Run` が終了コードにする |
| テスト | 手書きのテスト（OS ごと） | 各関数の単体テスト（メモリ FS とホスト FS の両方）、wasi-sdk でビルドした C プログラム（stdio、ファイル、ディレクトリ、リンク、pthreads）を変換して実行 |

## POSIX 拡張

`wasip1_posix_extension` は wasm2go 独自の import モジュールで、標準の wasi-libc は使いません。この ABI に合わせた libc でビルドしたゲストだけが import します。wasm2go のリポジトリにもその libc は含まれておらず、wasm2go のテストは手書きの WAT です。wasm2cs も手書きの WAT と、関数を直接呼ぶ単体テストで確かめています。

- 型は wasm2go の各関数の署名に合わせています。memory64 のゲストではポインタだけが i64 になり、長さや記述子は i32 のままです（preview1 の `*64` 版はすべての引数が i64）。
- エラーは負の errno で返します（-ENOSYS は -52）。ただし `fd_dup`、`fd_dup2`、`fd_dupfd`、`fd_closefrom` は wasm2go と同じく errno をそのまま返します。
- パスはゲストの絶対パスです。名前が最も長く一致する preopen のディレクトリの中で、preview1 と同じ規則（`..` とリンクを解決し、外は拒否）で解決します。
- 実装していない関数は `ENOSYS` を返します。関数はすべて `virtual` なので、ホストが必要なものだけ上書きできます。

| 分類 | wasm2cs | 備考 |
| --- | --- | --- |
| ファイル記述子（`fd_dup`、`fd_dup2`、`fd_dupfd`、`fd_cloexec`、`fd_closefrom`、`fd_chmod`、`fd_chown`、`fd_path`、`fd_filestat_ext`、`fd_flock`、`pipe`） | ✅ | dup した記述子はオフセットを共有し、最後の 1 つを閉じたときにファイルを閉じる。mode と所有者は `IWasiPosixFileSystem` の FS（`MemoryFileSystem`、Linux の `HostFileSystem`）が持つ。持たない FS は 0644 / 0755 と uid 0 を報告し、chmod と chown は ENOSYS。`flock` はインスタンス内のロック表 |
| `fd_lock`（fcntl のレコードロック）、`fd_ioctl`（端末） | 🟡 | `ENOTSUP`、`ENOTTY` を返す。wasm2go はホストのロックと端末を使う |
| パス（`path_access`、`path_chmod`、`path_chown`、`path_open_mode`、`path_create_directory_mode`、`path_filestat_ext`） | ✅ | 作るファイルとディレクトリの mode からゲストの umask を引く。`path_access` は所有者のビットで判定する |
| `path_mkfifo` | ✅ | Linux の `HostFileSystem`（`mknodat`）。開くと相手側を待ち、読み書きはオフセットなしの `read`/`write`。他の FS は ENOTSUP |
| 作業ディレクトリ、環境、umask（`proc_chdir`、`proc_setenv`、`proc_umask`） | ✅ | `WorkingDirectory`、`CurrentEnvironment`、`Umask` で読める。起動するコマンドに引き継ぐ |
| ソケット（`sock_open`、`sock_socket`、`sock_bind_addr`、`sock_listen`、`sock_connect`、`sock_connect_addr`、`sock_name`、`sock_sendto_addr`、`sock_recvfrom_addr`、`sock_getopt`、`sock_setopt`、`sock_timeout`、`sock_socketpair`、`sock_getaddrinfo`、`sock_resolve`、`sock_host_by_name`、`sock_reverse_addr`） | ✅ | IPv4、IPv6、Unix ドメイン、ストリームとデータグラム。接続先、待ち受け、名前解決は `AllowConnect`、`AllowListen`、`AllowResolve` が既定で拒否する。Unix ドメインのソケットファイルは `HostFileSystem` の下だけ。`socketpair` は Linux と macOS |
| `sock_service` | 🟡 | サービス DB を持たないので常に ENOENT（wasm2go も `Services` がなければ同じ） |
| コマンド（`proc_spawn`、`proc_exec`、`proc_wait`、`proc_wait_any`、`proc_wait_group`、`proc_kill`） | ✅ | `AllowCommand` が既定で拒否する。pid は 4194304 からのトークン。標準入出力はゲストの記述子（パイプ、ファイル、ソケット）との間で中継する。`exec` は起動したコマンドを待ち、その終わり方でゲストを終える（wasm2go と同じく Cygwin 式） |
| `proc_fork` | ❌ | ENOSYS。wasm2go はインスタンスのメモリとグローバルを複製する |
| シグナル（`proc_signal_register`、`proc_signal_dispositions`、`proc_signal_take`、`proc_signal_ignored`、`proc_terminate`、`proc_itimer`） | ✅ | ハンドラのあるシグナルは保留にしてスレッドの通知ワードを立てる。ないものは既定の動作。`setitimer` は `TimeProvider` のタイマーで SIGALRM を送る。ハンドラのあるシグナルが届くと、待っている `poll_oneoff`、`waitpid`、`flock` は `EINTR` で終わる（ソケットのブロッキング受信と accept はまだ） |
| ID、グループ、時間（`proc_ids`、`proc_groups`、`proc_getpgid`、`proc_setpgid`、`proc_setsid`、`proc_times`、`proc_priority`） | ✅ | ID は `Identity` から。プロセスグループとセッションはゲストの中の記録だけで、ホストのものは変えない。`proc_priority` は読むだけ |
| `proc_setids`、`proc_setgroups` | ❌ | ENOSYS（wasm2go も `ProcessChanges` がなければ同じ） |
| ユーザー DB、システム（`proc_user_*`、`proc_group_*`、`proc_uname`、`proc_syslog*`、`clock_zone`、`host_numbering`、`host_number_at`） | ✅ | `Users`、`System`、`Syslog` がなければ ENOENT / ENOSYS。`clock_zone` は .NET の `TimeZoneInfo` で、略称は `+09` のような数値形式（`UTC` を除く）。`host_numbering` は 0（ゲストの libc の番号をそのまま使う） |
| IPC、syscall（`ipc_*`、`sys_syscall`） | ❌ | ENOSYS |

## 追随の状況と残り

| 項目 | 状態 | メモ |
| --- | --- | --- |
| preview1 全 46 関数 | ✅ | |
| 既定で拒否する設定 | ✅ | |
| `proc_raise` の既定動作 | ✅ | |
| preopen したソケット | ✅ | |
| `poll_oneoff` の実際の待ち（stdin、ソケット） | ✅ | |
| wasi-threads | ✅ | |
| memory64 のゲスト（`*64` 版） | ✅ | |
| シグナルでの `EINTR`（待っている呼び出しを中断） | 🟡 | `poll_oneoff`、`waitpid`、`flock`。ソケットのブロッキング受信と accept はまだ |
| ホスト FS の openat 相当の閉じ込め | 🟡 | Linux は ✅（libc の `*at` を P/Invoke）。macOS と Windows は未対応 |
| ホストのハードリンク | ✅ | Linux は `linkat`。他は .NET 11 の `File.CreateHardLink`（パスでの操作） |
| `Errors`（ホストのエラーの通知） | ❌ | |
| POSIX 拡張 | 🟡 | 84 関数中 73 関数。残りは `fork`、`setuid` 系、System V IPC、`syscall` |
