using System.Runtime.InteropServices;

namespace Wasm2Cs.Wasi;

/// <summary>
/// <see cref="WasiSyscalls.Host"/> on Linux x64 and arm64: the guest's call, numbered as in the
/// Linux ABI (asm-generic, arm64's), is made as the host's call of the same name with libc's
/// <c>syscall</c>. arm64's numbers are the ABI's; x64's are looked up in the table below (Linux's
/// <c>scripts/syscall.tbl</c> against <c>arch/x86/entry/syscalls/syscall_64.tbl</c>, as in
/// wasm2go), and from 424 (<c>pidfd_send_signal</c>) up every architecture shares them.
/// </summary>
internal sealed unsafe class LinuxHostSyscalls : IWasiSyscalls
{
    /// <summary>The numbers below 424 that the ABI assigns: 0-243, 260-294 (the rest are the architecture's own or 32-bit only).</summary>
    internal static bool Assigned(long n) => n is >= 0 and <= 243 or >= 260 and <= 294 or >= 424 and <= 471;

    private const long PidfdSendSignal = 424;

    /// <summary>The host's number of the call, or -1 where the host has none.</summary>
    internal static long HostNumber(long n)
    {
        if (!Assigned(n)) return -1;
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 || n >= PidfdSendSignal) return n;
        return n < s_x64.Length ? s_x64[n] : -1;
    }

    // The Linux ABI's number -> x86-64's; -1 for none.
    private static readonly short[] s_x64 =
    [
        206, // 0 io_setup
        207, // 1 io_destroy
        209, // 2 io_submit
        210, // 3 io_cancel
        208, // 4 io_getevents
        188, // 5 setxattr
        189, // 6 lsetxattr
        190, // 7 fsetxattr
        191, // 8 getxattr
        192, // 9 lgetxattr
        193, // 10 fgetxattr
        194, // 11 listxattr
        195, // 12 llistxattr
        196, // 13 flistxattr
        197, // 14 removexattr
        198, // 15 lremovexattr
        199, // 16 fremovexattr
        79, // 17 getcwd
        212, // 18 lookup_dcookie
        290, // 19 eventfd2
        291, // 20 epoll_create1
        233, // 21 epoll_ctl
        281, // 22 epoll_pwait
        32, // 23 dup
        292, // 24 dup3
        72, // 25 fcntl
        294, // 26 inotify_init1
        254, // 27 inotify_add_watch
        255, // 28 inotify_rm_watch
        16, // 29 ioctl
        251, // 30 ioprio_set
        252, // 31 ioprio_get
        73, // 32 flock
        259, // 33 mknodat
        258, // 34 mkdirat
        263, // 35 unlinkat
        266, // 36 symlinkat
        265, // 37 linkat
        264, // 38 renameat
        166, // 39 umount2
        165, // 40 mount
        155, // 41 pivot_root
        180, // 42 nfsservctl
        137, // 43 statfs
        138, // 44 fstatfs
        76, // 45 truncate
        77, // 46 ftruncate
        285, // 47 fallocate
        269, // 48 faccessat
        80, // 49 chdir
        81, // 50 fchdir
        161, // 51 chroot
        91, // 52 fchmod
        268, // 53 fchmodat
        260, // 54 fchownat
        93, // 55 fchown
        257, // 56 openat
        3, // 57 close
        153, // 58 vhangup
        293, // 59 pipe2
        179, // 60 quotactl
        217, // 61 getdents64
        8, // 62 lseek
        0, // 63 read
        1, // 64 write
        19, // 65 readv
        20, // 66 writev
        17, // 67 pread64
        18, // 68 pwrite64
        295, // 69 preadv
        296, // 70 pwritev
        40, // 71 sendfile
        270, // 72 pselect6
        271, // 73 ppoll
        289, // 74 signalfd4
        278, // 75 vmsplice
        275, // 76 splice
        276, // 77 tee
        267, // 78 readlinkat
        262, // 79 newfstatat
        5, // 80 fstat
        162, // 81 sync
        74, // 82 fsync
        75, // 83 fdatasync
        277, // 84 sync_file_range
        283, // 85 timerfd_create
        286, // 86 timerfd_settime
        287, // 87 timerfd_gettime
        280, // 88 utimensat
        163, // 89 acct
        125, // 90 capget
        126, // 91 capset
        135, // 92 personality
        60, // 93 exit
        231, // 94 exit_group
        247, // 95 waitid
        218, // 96 set_tid_address
        272, // 97 unshare
        202, // 98 futex
        273, // 99 set_robust_list
        274, // 100 get_robust_list
        35, // 101 nanosleep
        36, // 102 getitimer
        38, // 103 setitimer
        246, // 104 kexec_load
        175, // 105 init_module
        176, // 106 delete_module
        222, // 107 timer_create
        224, // 108 timer_gettime
        225, // 109 timer_getoverrun
        223, // 110 timer_settime
        226, // 111 timer_delete
        227, // 112 clock_settime
        228, // 113 clock_gettime
        229, // 114 clock_getres
        230, // 115 clock_nanosleep
        103, // 116 syslog
        101, // 117 ptrace
        142, // 118 sched_setparam
        144, // 119 sched_setscheduler
        145, // 120 sched_getscheduler
        143, // 121 sched_getparam
        203, // 122 sched_setaffinity
        204, // 123 sched_getaffinity
        24, // 124 sched_yield
        146, // 125 sched_get_priority_max
        147, // 126 sched_get_priority_min
        148, // 127 sched_rr_get_interval
        219, // 128 restart_syscall
        62, // 129 kill
        200, // 130 tkill
        234, // 131 tgkill
        131, // 132 sigaltstack
        130, // 133 rt_sigsuspend
        13, // 134 rt_sigaction
        14, // 135 rt_sigprocmask
        127, // 136 rt_sigpending
        128, // 137 rt_sigtimedwait
        129, // 138 rt_sigqueueinfo
        15, // 139 rt_sigreturn
        141, // 140 setpriority
        140, // 141 getpriority
        169, // 142 reboot
        114, // 143 setregid
        106, // 144 setgid
        113, // 145 setreuid
        105, // 146 setuid
        117, // 147 setresuid
        118, // 148 getresuid
        119, // 149 setresgid
        120, // 150 getresgid
        122, // 151 setfsuid
        123, // 152 setfsgid
        100, // 153 times
        109, // 154 setpgid
        121, // 155 getpgid
        124, // 156 getsid
        112, // 157 setsid
        115, // 158 getgroups
        116, // 159 setgroups
        63, // 160 uname
        170, // 161 sethostname
        171, // 162 setdomainname
        97, // 163 getrlimit
        160, // 164 setrlimit
        98, // 165 getrusage
        95, // 166 umask
        157, // 167 prctl
        309, // 168 getcpu
        96, // 169 gettimeofday
        164, // 170 settimeofday
        159, // 171 adjtimex
        39, // 172 getpid
        110, // 173 getppid
        102, // 174 getuid
        107, // 175 geteuid
        104, // 176 getgid
        108, // 177 getegid
        186, // 178 gettid
        99, // 179 sysinfo
        240, // 180 mq_open
        241, // 181 mq_unlink
        242, // 182 mq_timedsend
        243, // 183 mq_timedreceive
        244, // 184 mq_notify
        245, // 185 mq_getsetattr
        68, // 186 msgget
        71, // 187 msgctl
        70, // 188 msgrcv
        69, // 189 msgsnd
        64, // 190 semget
        66, // 191 semctl
        220, // 192 semtimedop
        65, // 193 semop
        29, // 194 shmget
        31, // 195 shmctl
        30, // 196 shmat
        67, // 197 shmdt
        41, // 198 socket
        53, // 199 socketpair
        49, // 200 bind
        50, // 201 listen
        43, // 202 accept
        42, // 203 connect
        51, // 204 getsockname
        52, // 205 getpeername
        44, // 206 sendto
        45, // 207 recvfrom
        54, // 208 setsockopt
        55, // 209 getsockopt
        48, // 210 shutdown
        46, // 211 sendmsg
        47, // 212 recvmsg
        187, // 213 readahead
        12, // 214 brk
        11, // 215 munmap
        25, // 216 mremap
        248, // 217 add_key
        249, // 218 request_key
        250, // 219 keyctl
        56, // 220 clone
        59, // 221 execve
        9, // 222 mmap
        221, // 223 fadvise64
        167, // 224 swapon
        168, // 225 swapoff
        10, // 226 mprotect
        26, // 227 msync
        149, // 228 mlock
        150, // 229 munlock
        151, // 230 mlockall
        152, // 231 munlockall
        27, // 232 mincore
        28, // 233 madvise
        216, // 234 remap_file_pages
        237, // 235 mbind
        239, // 236 get_mempolicy
        238, // 237 set_mempolicy
        256, // 238 migrate_pages
        279, // 239 move_pages
        297, // 240 rt_tgsigqueueinfo
        298, // 241 perf_event_open
        288, // 242 accept4
        299, // 243 recvmmsg
        -1, // 244 (none)
        -1, // 245 (none)
        -1, // 246 (none)
        -1, // 247 (none)
        -1, // 248 (none)
        -1, // 249 (none)
        -1, // 250 (none)
        -1, // 251 (none)
        -1, // 252 (none)
        -1, // 253 (none)
        -1, // 254 (none)
        -1, // 255 (none)
        -1, // 256 (none)
        -1, // 257 (none)
        -1, // 258 (none)
        -1, // 259 (none)
        61, // 260 wait4
        302, // 261 prlimit64
        300, // 262 fanotify_init
        301, // 263 fanotify_mark
        303, // 264 name_to_handle_at
        304, // 265 open_by_handle_at
        305, // 266 clock_adjtime
        306, // 267 syncfs
        308, // 268 setns
        307, // 269 sendmmsg
        310, // 270 process_vm_readv
        311, // 271 process_vm_writev
        312, // 272 kcmp
        313, // 273 finit_module
        314, // 274 sched_setattr
        315, // 275 sched_getattr
        316, // 276 renameat2
        317, // 277 seccomp
        318, // 278 getrandom
        319, // 279 memfd_create
        321, // 280 bpf
        322, // 281 execveat
        323, // 282 userfaultfd
        324, // 283 membarrier
        325, // 284 mlock2
        326, // 285 copy_file_range
        327, // 286 preadv2
        328, // 287 pwritev2
        329, // 288 pkey_mprotect
        330, // 289 pkey_alloc
        331, // 290 pkey_free
        332, // 291 statx
        333, // 292 io_pgetevents
        334, // 293 rseq
        320, // 294 kexec_file_load
    ];

    public WasiErrno Syscall(in WasiSyscall call, out long result)
    {
        result = 0;
        long n = HostNumber(call.Number);
        if (n < 0) return WasiErrno.NoSys;
        if (call.Forked)
        {
            var err = WasiSyscalls.ForkedCall(call);
            if (err != WasiErrno.Success) return err;
        }
        Span<long> a = stackalloc long[6];
        for (int i = 0; i < 6; i++)
        {
            ulong v = call.Args[i];
            if ((call.Pointers & (1u << i)) != 0)
            {
                if (v > call.MemorySize) return WasiErrno.Fault;
                v = (ulong)call.MemoryBase + v;
            }
            a[i] = (long)v;
        }
        long r = syscall(n, a[0], a[1], a[2], a[3], a[4], a[5]);
        if (r == -1)
        {
            int e = Marshal.GetLastPInvokeError();
            if (e != 0) return LinuxAtFileSystem.Errno(e);
        }
        result = r;
        return WasiErrno.Success;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern long syscall(long number, long a0, long a1, long a2, long a3, long a4, long a5);
}
