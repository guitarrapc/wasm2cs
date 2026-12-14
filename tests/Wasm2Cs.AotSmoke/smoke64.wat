;; A guarded memory64 of one page: the code compares an address with the reservation's limit, and
;; the guard after it covers the offset and width.
(module
  (memory i64 1 2)
  (func (export "load") (param i64) (result i32) (i32.load (local.get 0)))
  ;; An offset of 4 GiB: covered by the guard.
  (func (export "loadMid") (param i64) (result i32) (i32.load offset=0x100000000 (local.get 0)))
  ;; An offset the guard cannot cover: the exact check.
  (func (export "loadFar") (param i64) (result i64) (i64.load offset=0xfffffffffffffff0 (local.get 0)))
  (func (export "grow") (param i64) (result i64) (memory.grow (local.get 0))))
