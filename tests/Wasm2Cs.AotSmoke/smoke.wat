;; A guarded memory of one page: loads and stores past it fault, and must trap.
(module
  (memory 1 2)
  (func (export "load") (param i32) (result i32) (i32.load (local.get 0)))
  (func (export "store") (param i32 i32) (i32.store (local.get 0) (local.get 1)))
  ;; The farthest a 32-bit access can reach: address and offset both near 4 GiB.
  (func (export "loadFar") (param i32) (result i64) (i64.load offset=0xfffffff8 (local.get 0)))
  (func (export "grow") (param i32) (result i32) (memory.grow (local.get 0))))
