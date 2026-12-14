// Turns a fault inside a guarded linear memory into a trap the .NET runtime can raise.
//
// .NET ends the process on an access violation outside the null page, so a guest's access past
// its memory could not become a WebAssembly trap. This handler, installed in front of the
// runtime's own for SIGSEGV and SIGBUS, looks up the fault address among the registered
// reservations. Inside one, it marks the thread and rewrites the address to 0 before it calls the
// runtime's handler, which then raises a NullReferenceException at the faulting instruction; the
// generated code turns that exception into WasmTrap when the mark is set (wasm2cs_guard_take).
// Every other fault reaches the runtime's handler unchanged.
//
// The handler only reads the registry: lock-free slots of [lo, hi) written with atomics.

#define _GNU_SOURCE
#include <signal.h>
#include <stdint.h>
#include <string.h>

#define SLOTS 4096

static struct { uintptr_t lo, hi; } ranges[SLOTS];
static struct sigaction prev_segv, prev_bus;
static int installed;
static __thread __attribute__((tls_model("initial-exec"))) int guest_fault;

static int in_guest(uintptr_t a)
{
	for (int i = 0; i < SLOTS; i++) {
		uintptr_t lo = __atomic_load_n(&ranges[i].lo, __ATOMIC_ACQUIRE);
		if (lo != 0 && a >= lo && a < __atomic_load_n(&ranges[i].hi, __ATOMIC_ACQUIRE)) return 1;
	}
	return 0;
}

static void chain(struct sigaction *prev, int sig, siginfo_t *si, void *uc)
{
	if (prev->sa_flags & SA_SIGINFO) {
		prev->sa_sigaction(sig, si, uc);
	} else if (prev->sa_handler == SIG_DFL || prev->sa_handler == SIG_IGN) {
		// Nothing to hand the fault to: restore the default action, and the fault repeats.
		signal(sig, SIG_DFL);
	} else {
		prev->sa_handler(sig);
	}
}

static void handler(int sig, siginfo_t *si, void *uc)
{
	if (in_guest((uintptr_t)si->si_addr)) {
		guest_fault = 1;
		si->si_addr = 0;
		// macOS reports an access to a PROT_NONE page as SIGBUS, and NativeAOT handles only
		// SIGSEGV: the runtime is shown a null dereference whatever the signal.
		if (sig == SIGBUS) {
			sig = SIGSEGV;
			si->si_signo = SIGSEGV;
			si->si_code = SEGV_ACCERR;
		}
	}
	chain(sig == SIGBUS ? &prev_bus : &prev_segv, sig, si, uc);
}

// Installs the handler once. Returns 0, or -1 when sigaction fails.
int wasm2cs_guard_install(void)
{
	if (__atomic_load_n(&installed, __ATOMIC_ACQUIRE)) return 0;
	struct sigaction sa;
	memset(&sa, 0, sizeof sa);
	sa.sa_sigaction = handler;
	sa.sa_flags = SA_SIGINFO | SA_ONSTACK | SA_NODEFER;
	sigemptyset(&sa.sa_mask);
	if (sigaction(SIGSEGV, &sa, &prev_segv) != 0) return -1;
	if (sigaction(SIGBUS, &sa, &prev_bus) != 0) return -1;
	__atomic_store_n(&installed, 1, __ATOMIC_RELEASE);
	return 0;
}

// Registers [lo, hi). Returns the slot, or -1 when every slot is taken.
int wasm2cs_guard_register(uintptr_t lo, uintptr_t hi)
{
	for (int i = 0; i < SLOTS; i++) {
		uintptr_t expected = 0;
		if (__atomic_load_n(&ranges[i].lo, __ATOMIC_RELAXED) != 0) continue;
		// Claim the slot with a marker the handler cannot match (hi is still 0), then publish.
		__atomic_store_n(&ranges[i].hi, 0, __ATOMIC_RELEASE);
		if (__atomic_compare_exchange_n(&ranges[i].lo, &expected, lo, 0, __ATOMIC_ACQ_REL, __ATOMIC_RELAXED)) {
			__atomic_store_n(&ranges[i].hi, hi, __ATOMIC_RELEASE);
			return i;
		}
	}
	return -1;
}

void wasm2cs_guard_unregister(int slot)
{
	if (slot < 0 || slot >= SLOTS) return;
	__atomic_store_n(&ranges[slot].hi, 0, __ATOMIC_RELEASE);
	__atomic_store_n(&ranges[slot].lo, 0, __ATOMIC_RELEASE);
}

// Whether the last fault on this thread was in a guarded memory; clears the mark.
int wasm2cs_guard_take(void)
{
	int f = guest_fault;
	guest_fault = 0;
	return f;
}
