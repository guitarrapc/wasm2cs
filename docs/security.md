# Security model

A translated module is ordinary C# code in your process, so isolation
cannot come from a separate engine. wasm2cs builds it into the generated
code instead, in two layers; the third that wasm2go has, CPU limits, is
not implemented yet.

| Layer | Threat | Mechanism | Cost |
|---|---|---|---|
| [Memory](#memory-confinement) | the guest reads or writes host memory | a bounds check per access, or a guarded reservation | one compare per access by default; none for wasm32 with `--no-bounds-checks` |
| [Host access](#host-access) | the guest opens files, sockets or processes | deny-by-default WASI configuration | none |
| [CPU](#cpu-limits) | the guest never returns | not implemented | — |

## Memory confinement

```
            the instance's reservation (no access)
┌──────────────────────┬───────────────────────────┬──────────────────┐
│ committed pages      │ not yet grown             │ guard            │
│ read / write         │ faults                    │ faults           │
└──────────────────────┴───────────────────────────┴──────────────────┘
0                 memory.size                    limit        limit + 4 GiB
```

- **Default**: every access is checked against `memory.size` (`W.Ea`),
  and an access outside it throws `WasmTrap` with the spec's message.
  This works on every host .NET runs on.
- **`--no-bounds-checks`**: for a module you trust. Each linear memory
  sits at the start of a reservation (mmap or VirtualAlloc) of its limit
  plus a 4 GiB guard. A base plus a u32 address plus a u32 offset cannot
  leave the reservation, so accesses carry **no check**; the instance
  refuses a memory that is not guarded.
- **Faults do not become traps**: with `--no-bounds-checks`, an access
  outside the committed pages faults and ends the process. .NET does not
  let the fault be caught as wasm2go turns it into an error.
- **memory64**: always bounds checked, whatever the flags.
- **`memory.grow`** commits pages in place. The memory never moves and
  never grows past the limit.

## Host access

`new WasiConfig()` gives the guest no arguments, no environment, no
files, no network, and no process spawn. Every capability is a property
the embedder sets:

| Capability | Granted by |
|---|---|
| Files | `Preopens` (`WasiPreopen.HostDirectory(guest, host)` is confined to that directory; `MemoryFileSystem`; any `IWasiFileSystem` is a policy) |
| Network | `Sockets` the host opened, and the `AllowConnect`, `AllowListen`, `AllowResolve` hooks, asked per operation |
| Processes | `AllowCommand` hook, asked with the full command |
| Identity, clock, randomness | `Identity`, `TimeProvider`, `Random` (isolated values by default) |
| Host databases | `Users`, `System`, `Syslog` (none by default) |

See [WASI runtime](wasi.md) for the full reference.

## CPU limits

wasm2cs has no step budget and no `Interrupt()` yet: a guest that never
returns holds its thread. Run an untrusted guest where the host can give
up on it, such as a process of its own.
