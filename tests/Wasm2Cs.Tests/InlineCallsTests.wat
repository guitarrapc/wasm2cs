;; InlineCallsTests: small functions that make calls, inlined into loops or not.
(module
  (memory 1)
  ;; Too big to inline outside a loop: get's slow path.
  (func $slow (param $i i32) (result i32)
    (i32.add
      (i32.mul (local.get $i) (i32.const 7))
      (i32.xor (i32.shr_u (local.get $i) (i32.const 3)) (i32.const 0x5a5a))))
  ;; An accessor: a load on its fast path, a call on its slow path. Inlined into sum's loop.
  (func $get (param $i i32) (result i32)
    (if (i32.lt_u (local.get $i) (i32.const 100))
      (then (return (i32.load (i32.shl (local.get $i) (i32.const 2))))))
    (call $slow (local.get $i)))
  ;; Every way through calls: stays a call.
  (func $wrap (param $i i32) (result i32)
    (i32.add (call $slow (local.get $i)) (i32.const 1)))
  (func (export "fill") (param $n i32)
    (local $i i32)
    (block $done
      (loop $l
        (br_if $done (i32.ge_u (local.get $i) (local.get $n)))
        (i32.store (i32.shl (local.get $i) (i32.const 2)) (i32.mul (local.get $i) (i32.const 3)))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $l))))
  (func $sum (export "sum") (param $n i32) (result i32)
    (local $i i32) (local $s i32)
    (block $done
      (loop $l
        (br_if $done (i32.ge_u (local.get $i) (local.get $n)))
        (local.set $s (i32.add (local.get $s) (call $get (local.get $i))))
        (local.set $s (i32.add (local.get $s) (call $wrap (local.get $i))))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $l)))
    ;; Outside the loop: stays a call.
    (i32.add (local.get $s) (call $get (local.get $n)))))
