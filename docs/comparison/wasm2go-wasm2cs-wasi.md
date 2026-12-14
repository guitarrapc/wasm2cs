# wasm2go と wasm2cs の WASI 対比

WASI の実装（wasm2go が生成コードと一緒に出す `WasiStubs`、wasm2cs の `Wasm2Cs.Wasi`）を比べた表です。基準の版と記号は [README](README.md) にあります。変換器そのものの対比は [機能](wasm2go-wasm2cs-features.md) と [実装](wasm2go-wasm2cs-implementation.md) を参照してください。

## 範囲

| ABI | 内容 | wasm2go | wasm2cs |
| --- | --- | --- | --- |
| `wasi_snapshot_preview1` | WASI preview1 の 46 関数。wasi-sdk などの標準の wasi-libc が使う | ✅ 全関数 | ✅ 全関数 |
| `wasi.thread-spawn` | wasi-threads。`wasm32-wasip1-threads` の pthreads が使う | ✅ ゴルーチン | ✅ .NET のスレッド |
| `wasip1_posix_extension` | wasm2go 独自の POSIX 拡張 ABI（約 90 関数）。この ABI で作った libc のゲストだけが使う | ✅ | ❌（下の「POSIX 拡張」） |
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
| `proc_raise` | ✅ | 既定の動作: 無視されるシグナル（SIGCHLD など）と停止系は何もしない。他は `WasiSignalException` で終了（`Run` は 128 + シグナル番号）。wasm2go はゲストがハンドラを登録できる（POSIX 拡張） |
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
| ネットワーク | `NetAccess`、`Dial`、`Listen`、`Resolve`（nil は拒否） | `Sockets`（ホストが開いたソケットを渡す）。preview1 にはソケットを作る関数がない |
| 子プロセス | `Exec` | ― |
| 時計 | `MonotonicClock` | `TimeProvider`（REALTIME、MONOTONIC、待ち） |
| 乱数 | ― | `Random` |
| プロセスの属性、シグナル、fork、ユーザー DB など | `Process`、`ProcessChanges`、`Signals`、`Fork`、`Users`、`System`、`Services`、`Syslog`、`Numbering` | ―（POSIX 拡張の機能） |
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

## POSIX 拡張（wasm2cs は未対応）

`wasip1_posix_extension` は wasm2go 独自の import モジュールで、標準の wasi-libc は使いません。この ABI に合わせた libc でビルドしたゲストだけが import します。wasm2go のリポジトリにもその libc は含まれておらず、テストは手書きの WAT です。そのため wasm2cs では、この ABI を使う実際のゲスト（libc）が用意できた時点で、それを使って検証しながら実装する方針です。

| 分類 | 主な関数 | 数 |
| --- | --- | --- |
| ファイル記述子 | `fd_dup`、`fd_dup2`、`fd_dupfd`、`fd_cloexec`、`fd_closefrom`、`fd_chmod`、`fd_chown`、`fd_flock`、`fd_lock`、`fd_ioctl`、`fd_path`、`fd_filestat_ext`、`pipe` | 13 |
| パス | `path_access`、`path_chmod`、`path_chown`、`path_mkfifo`、`path_open_mode`、`path_create_directory_mode`、`path_filestat_ext` | 7 |
| プロセス | `proc_spawn`、`proc_exec`、`proc_fork`、`proc_wait*`、`proc_kill`、`proc_terminate`、`proc_signal_*`、`proc_itimer`、`proc_ids`、`proc_setids`、`proc_groups`、`proc_setpgid`、`proc_setsid`、`proc_umask`、`proc_times`、`proc_priority`、`proc_chdir`、`proc_setenv` など | 約 35 |
| ユーザー DB、システム | `proc_user_*`、`proc_group_*`、`proc_uname`、`proc_syslog*`、`clock_zone`、`host_number*` | 約 13 |
| ソケット | `sock_open`、`sock_socket`、`sock_socketpair`、`sock_connect*`、`sock_bind_addr`、`sock_listen`、`sock_name`、`sock_getaddrinfo`、`sock_resolve`、`sock_*opt`、`sock_timeout` など | 約 20 |
| IPC、syscall | `ipc_*`（System V の共有メモリ、セマフォ、メッセージ）、`sys_syscall` | 8 |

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
| シグナルでの `EINTR`（ホストから guest への通知） | ❌ | preview1 だけではハンドラがないため、POSIX 拡張と一緒に検討 |
| ホスト FS の openat 相当の閉じ込め | 🟡 | Linux は ✅（libc の `*at` を P/Invoke）。macOS と Windows は未対応 |
| ホストのハードリンク | 🟡 | Linux は ✅。macOS と Windows は未対応 |
| `Errors`（ホストのエラーの通知） | ❌ | |
| POSIX 拡張 | ❌ | 下記の理由で保留 |
