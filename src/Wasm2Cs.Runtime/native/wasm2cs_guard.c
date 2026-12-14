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
//
// On macOS the JIT's runtime (CoreCLR) takes hardware faults as Mach exceptions on a port it
// sets for each thread, before any signal is sent: see the Mach section at the end.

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
// (The Mach server below sets the mark of the faulting thread through the address it recorded.)
int wasm2cs_guard_take(void)
{
	int f = guest_fault;
	guest_fault = 0;
	return f;
}

#ifdef __APPLE__
// ---------------------------------------------------------------- Mach exceptions (CoreCLR)
//
// CoreCLR on macOS sets, for each thread it knows, an EXC_BAD_ACCESS port of its own
// (EXCEPTION_DEFAULT | MACH_EXCEPTION_CODES), and turns the exception into a managed one from
// the code of the message: the second code is the fault address. wasm2cs_guard_attach_thread
// puts a port of ours in front of the runtime's on the calling thread. Our server receives the
// exception first; for an address inside a registered reservation it marks the faulting thread
// and clears the address, and in every case it forwards the message to the runtime's port, with
// the kernel's reply port, so that the runtime answers the kernel itself. The runtime then raises
// a NullReferenceException at the faulting instruction, as on Linux.

#include <mach/mach.h>
#include <pthread.h>

#pragma pack(push, 4)
typedef struct {
	mach_msg_header_t head;
	mach_msg_body_t body;
	mach_msg_port_descriptor_t thread;
	mach_msg_port_descriptor_t task;
	NDR_record_t ndr;
	exception_type_t exception;
	mach_msg_type_number_t code_count;
	int64_t code[2];
} exc_request;
typedef struct {
	mach_msg_header_t head;
	NDR_record_t ndr;
	kern_return_t ret;
} exc_reply;
#pragma pack(pop)

// mach_exception_raise, the message of EXCEPTION_DEFAULT | MACH_EXCEPTION_CODES.
#define MACH_EXCEPTION_RAISE_ID 2405

// The threads in front of whose runtime port ours sits: the thread's port name, the port the
// runtime set (where we forward), and the address of the thread's mark.
#define THREADS 4096
static struct { mach_port_t thread, forward; int *mark; } threads[THREADS];
static mach_port_t server_port, relay_port;
static pthread_mutex_t attach_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_key_t detach_key;
static __thread __attribute__((tls_model("initial-exec"))) int attached;

static int find_thread(mach_port_t t)
{
	for (int i = 0; i < THREADS; i++)
		if (__atomic_load_n(&threads[i].thread, __ATOMIC_ACQUIRE) == t) return i;
	return -1;
}

// Answers the kernel's exception message with the given result.
static void reply_to_kernel(mach_port_t reply, kern_return_t ret)
{
	exc_reply rep;
	memset(&rep, 0, sizeof rep);
	rep.head.msgh_bits = MACH_MSGH_BITS(MACH_MSG_TYPE_MOVE_SEND_ONCE, 0);
	rep.head.msgh_remote_port = reply;
	rep.head.msgh_size = sizeof rep.head + sizeof rep.ndr + sizeof rep.ret;
	rep.head.msgh_id = MACH_EXCEPTION_RAISE_ID + 100;
	rep.ndr = NDR_record;
	rep.ret = ret;
	if (MACH_PORT_VALID(reply))
		mach_msg(&rep.head, MACH_SEND_MSG, rep.head.msgh_size, 0, MACH_PORT_NULL, MACH_MSG_TIMEOUT_NONE, MACH_PORT_NULL);
}

static void *server(void *arg)
{
	(void)arg;
	union { exc_request req; char buf[1024]; } msg;
	for (;;) {
		memset(&msg.req.head, 0, sizeof msg.req.head);
		if (mach_msg(&msg.req.head, MACH_RCV_MSG | MACH_RCV_LARGE, 0, sizeof msg, server_port,
		             MACH_MSG_TIMEOUT_NONE, MACH_PORT_NULL) != MACH_MSG_SUCCESS) continue;
		exc_request *r = &msg.req;
		mach_port_t reply = r->head.msgh_remote_port;
		int i = -1;
		if (r->head.msgh_id == MACH_EXCEPTION_RAISE_ID && (r->head.msgh_bits & MACH_MSGH_BITS_COMPLEX))
			i = find_thread(r->thread.name);
		if (i < 0) {
			// Not a thread we attached (a race with its exit): a failure makes the kernel try the
			// next handler (the task's, then a signal).
			r->head.msgh_remote_port = MACH_PORT_NULL;
			mach_msg_destroy(&r->head);
			reply_to_kernel(reply, KERN_FAILURE);
			continue;
		}
		if (r->exception == EXC_BAD_ACCESS && r->code_count == 2 && in_guest((uintptr_t)r->code[1])) {
			*threads[i].mark = 1;
			r->code[1] = 0;
		}
		// Relay to the runtime's port and wait for its answer on a reply port of ours, then answer
		// the kernel with it. The kernel's reply port cannot be handed on (it is a strict reply port:
		// the kernel kills a task that moves it), so the message is copied, thread and task rights
		// included, and the rights we received are released.
		mach_port_t thread = r->thread.name, task = r->task.name;
		r->head.msgh_bits = MACH_MSGH_BITS_COMPLEX | MACH_MSGH_BITS(MACH_MSG_TYPE_COPY_SEND, MACH_MSG_TYPE_MAKE_SEND_ONCE);
		r->head.msgh_remote_port = threads[i].forward;
		r->head.msgh_local_port = relay_port;
		r->head.msgh_voucher_port = MACH_PORT_NULL;
		r->thread.disposition = MACH_MSG_TYPE_COPY_SEND;
		r->task.disposition = MACH_MSG_TYPE_COPY_SEND;
		// The answer arrives in the same buffer.
		kern_return_t ret = KERN_FAILURE;
		if (mach_msg(&r->head, MACH_SEND_MSG | MACH_RCV_MSG, r->head.msgh_size, sizeof msg, relay_port,
		             MACH_MSG_TIMEOUT_NONE, MACH_PORT_NULL) == MACH_MSG_SUCCESS)
			ret = ((exc_reply *)&msg)->ret;
		mach_port_deallocate(mach_task_self(), thread);
		mach_port_deallocate(mach_task_self(), task);
		reply_to_kernel(reply, ret);
	}
	return NULL;
}

static void detach(void *arg)
{
	int i = (int)(intptr_t)arg - 1;
	if (i < 0) return;
	pthread_mutex_lock(&attach_lock);
	mach_port_t t = threads[i].thread;
	mach_port_t f = threads[i].forward;
	__atomic_store_n(&threads[i].thread, MACH_PORT_NULL, __ATOMIC_RELEASE);
	threads[i].forward = MACH_PORT_NULL;
	threads[i].mark = NULL;
	pthread_mutex_unlock(&attach_lock);
	if (f != MACH_PORT_NULL) mach_port_deallocate(mach_task_self(), f);
	if (t != MACH_PORT_NULL) mach_port_deallocate(mach_task_self(), t);
}

// Starts the server that forwards to the runtime's ports. Returns 0, or -1.
int wasm2cs_guard_install_mach(void)
{
	pthread_mutex_lock(&attach_lock);
	int ok = server_port != MACH_PORT_NULL;
	if (!ok) {
		mach_port_t port = MACH_PORT_NULL;
		pthread_t th;
		pthread_attr_t attr;
		if (mach_port_allocate(mach_task_self(), MACH_PORT_RIGHT_RECEIVE, &port) == KERN_SUCCESS &&
		    mach_port_insert_right(mach_task_self(), port, port, MACH_MSG_TYPE_MAKE_SEND) == KERN_SUCCESS &&
		    mach_port_allocate(mach_task_self(), MACH_PORT_RIGHT_RECEIVE, &relay_port) == KERN_SUCCESS &&
		    pthread_key_create(&detach_key, detach) == 0) {
			server_port = port;
			pthread_attr_init(&attr);
			pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
			ok = pthread_create(&th, &attr, server, NULL) == 0;
			pthread_attr_destroy(&attr);
			if (!ok) server_port = MACH_PORT_NULL;
		}
	}
	pthread_mutex_unlock(&attach_lock);
	return ok ? 0 : -1;
}

// Puts our port in front of the runtime's EXC_BAD_ACCESS port on the calling thread, once.
// Returns 1 when the thread is attached, 0 when it cannot be (no port of the runtime's to
// forward to, or every slot taken).
int wasm2cs_guard_attach_thread(void)
{
	if (attached) return attached > 0;
	if (server_port == MACH_PORT_NULL) return 0;
	mach_port_t self = mach_thread_self();
	exception_mask_t masks[EXC_TYPES_COUNT];
	mach_port_t handlers[EXC_TYPES_COUNT];
	exception_behavior_t behaviors[EXC_TYPES_COUNT];
	thread_state_flavor_t flavors[EXC_TYPES_COUNT];
	mach_msg_type_number_t count = EXC_TYPES_COUNT;
	if (thread_get_exception_ports(self, EXC_MASK_BAD_ACCESS, masks, &count, handlers, behaviors, flavors) != KERN_SUCCESS || count != 1 ||
	    !MACH_PORT_VALID(handlers[0]) || handlers[0] == server_port ||
	    behaviors[0] != (exception_behavior_t)(EXCEPTION_DEFAULT | MACH_EXCEPTION_CODES)) {
		for (mach_msg_type_number_t k = 0; k < count; k++)
			if (MACH_PORT_VALID(handlers[k])) mach_port_deallocate(mach_task_self(), handlers[k]);
		mach_port_deallocate(mach_task_self(), self);
		attached = -1;
		return 0;
	}
	pthread_mutex_lock(&attach_lock);
	int i = find_thread(MACH_PORT_NULL);
	if (i >= 0) {
		threads[i].forward = handlers[0];
		threads[i].mark = &guest_fault;
		__atomic_store_n(&threads[i].thread, self, __ATOMIC_RELEASE);
	}
	pthread_mutex_unlock(&attach_lock);
	if (i < 0 || thread_set_exception_ports(self, EXC_MASK_BAD_ACCESS, server_port,
	                                        EXCEPTION_DEFAULT | MACH_EXCEPTION_CODES, THREAD_STATE_NONE) != KERN_SUCCESS) {
		if (i >= 0) detach((void *)(intptr_t)(i + 1));
		else { mach_port_deallocate(mach_task_self(), handlers[0]); mach_port_deallocate(mach_task_self(), self); }
		attached = -1;
		return 0;
	}
	pthread_setspecific(detach_key, (void *)(intptr_t)(i + 1));
	attached = 1;
	return 1;
}
#else
// Elsewhere faults arrive as signals only.
int wasm2cs_guard_install_mach(void) { return -1; }
int wasm2cs_guard_attach_thread(void) { return 0; }
#endif
