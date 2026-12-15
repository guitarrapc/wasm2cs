(module
  (memory (export "mem") 1)
  (func $poke (param $a i32) (param $v i32) (i32.store (local.get $a) (local.get $v)))
  ;; A dispatch loop like Go's: a br_table on $pc at the loop's top.
  (func (export "dispatch") (param $pc i32) (param $n i32) (result i32) (local $acc i32)
    (block $exit
      (loop $top
        (block $c3 (block $c2 (block $c1 (block $c0
          (br_table $c0 $c1 $c2 $c3 (local.get $pc)))
          ;; case 0
          (local.set $acc (i32.add (local.get $acc) (i32.const 1)))
          (local.set $pc (i32.const 1))
          (br $top))
         ;; case 1
         (local.set $acc (i32.mul (local.get $acc) (i32.const 2)))
         (if (i32.eqz (local.get $n)) (then (local.set $pc (i32.const 3)) (br $top)))
         (local.set $n (i32.sub (local.get $n) (i32.const 1)))
         (local.set $pc (i32.const 2))
         (br $top))
        ;; case 2
        (local.set $acc (i32.add (local.get $acc) (i32.const 3)))
        (local.set $pc (i32.const 0))
        (br_if $top (i32.const 1))
        (unreachable))
      ;; case 3 and beyond
      (br $exit)))
    (local.get $acc))
  ;; Stores through another base may hit the same bytes.
  (func (export "alias") (param $a i32) (param $b i32) (result i32)
    (i32.store (local.get $a) (i32.const 1))
    (i32.store (local.get $b) (i32.const 2))
    (i32.load (local.get $a)))
  ;; A narrower store inside the bytes of a load.
  (func (export "overlap") (param $a i32) (result i32) (local $x i32)
    (i32.store (local.get $a) (i32.const 0x11223344))
    (local.set $x (i32.load (local.get $a)))
    (i32.store16 offset=2 (local.get $a) (i32.const 0x5566))
    (i32.add (local.get $x) (i32.load (local.get $a))))
  ;; The base changes between two loads of the same expression.
  (func (export "rebase") (param $a i32) (result i32) (local $x i32)
    (i32.store (local.get $a) (i32.const 7))
    (i32.store offset=4 (local.get $a) (i32.const 9))
    (local.set $x (i32.load (local.get $a)))
    (local.set $a (i32.add (local.get $a) (i32.const 4)))
    (i32.add (i32.mul (local.get $x) (i32.const 100)) (i32.load (local.get $a))))
  ;; A stored local changes before the load: the load reads what was stored.
  (func (export "stale") (param $a i32) (param $v i32) (result i32)
    (i32.store (local.get $a) (local.get $v))
    (local.set $v (i32.const 5))
    (i32.add (i32.mul (i32.load (local.get $a)) (i32.const 10)) (local.get $v)))
  ;; Other widths and types of the same bytes.
  (func (export "kinds") (param $a i32) (result i64)
    (i64.store (local.get $a) (i64.const -2))
    (i64.add
      (i64.extend_i32_u (i32.load (local.get $a)))
      (i64.add (i64.load8_s (local.get $a)) (i64.load (local.get $a)))))
  ;; A call writes memory.
  (func (export "call") (param $a i32) (result i32) (local $x i32)
    (local.set $x (i32.load (local.get $a)))
    (call $poke (local.get $a) (i32.add (local.get $x) (i32.const 1)))
    (i32.add (local.get $x) (i32.load (local.get $a))))
  ;; A label joins paths with different values.
  (func (export "join") (param $a i32) (param $c i32) (result i32)
    (i32.store (local.get $a) (i32.const 3))
    (drop (i32.load (local.get $a)))
    (if (local.get $c) (then (i32.store (local.get $a) (i32.const 4))))
    (i32.load (local.get $a)))
  ;; Redundant loads and a forwarded store, which the pass removes.
  (func (export "repeat") (param $a i32) (result i32)
    (i32.store offset=8 (local.get $a) (i32.const 6))
    (i32.add (i32.add (i32.load offset=8 (local.get $a)) (i32.load offset=8 (local.get $a)))
      (i32.load offset=8 (local.get $a))))
;; Bounds checks: the second load is covered by the first, the third is not.
  (func (export "covered") (param $a i32) (result i32)
    (i32.add (i32.add (i32.load offset=4 (local.get $a)) (i32.load (local.get $a)))
      (i32.load offset=8 (local.get $a))))
;; A memory grown by a call, then by memory.grow: the new pages are in bounds.
  (func $grow (drop (memory.grow (i32.const 1))))
  (func (export "grown") (param $a i32) (result i32)
    (drop (i32.load (local.get $a)))
    (call $grow)
    (i32.store offset=65536 (local.get $a) (i32.const 5))
    (drop (memory.grow (i32.const 1)))
    (i32.store offset=131072 (local.get $a) (i32.const 6))
    (i32.add (i32.load offset=65536 (local.get $a)) (i32.load offset=131072 (local.get $a))))
;; A loaded value found again while a lower stack entry still waits for its temp.
  (func (export "depth") (param $a i32) (param $x i32) (result i32)
    (call $poke (local.get $a) (i32.const 40))
    (drop (i32.load (local.get $a)))
    (i32.add (local.get $x) (i32.const 1))
    (i32.load (local.get $a))
    (block)
    i32.add)
  ;; A stored value that reads a local, which changes while the loaded copy is on the stack.
  (func (export "notconst") (param $a i32) (param $x i32) (result i32)
    (i32.store (local.get $a) (i32.sub (i32.const 100) (local.get $x)))
    (i32.load (local.get $a))
    (local.set $x (i32.const 0))
    (local.get $x)
    i32.add)
;; A found temp that materializing the stack overwrites before it is copied.
  (func (export "clobber") (param $a i32) (result i32)
    (call $poke (local.get $a) (i32.const 5))
    (i32.load (local.get $a))
    (i32.load (local.get $a))
    i32.add
    (i32.load (local.get $a))
    i32.add)
)
