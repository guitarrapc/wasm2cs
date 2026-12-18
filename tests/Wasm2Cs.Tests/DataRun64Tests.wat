;; The same for a 64-bit memory (W.InitActiveRun64).
(module
  (memory (export "mem") i64 1)
  (data (i64.const 0) "a")
  (data (i64.const 1) "bc")
  (data (i64.const 3) "def")
  (data (i64.const 65534) "gh")
  (func (export "load8") (param i64) (result i32) (i32.load8_u (local.get 0))))
