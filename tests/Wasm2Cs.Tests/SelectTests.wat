(module
  (memory 1)
  ;; Writes n pseudo-random i64 values from seed, then returns their unsigned minimum, signed
  ;; maximum and the sum of an i32 select on their low halves: selects on data the loop loads.
  (func (export "data") (param $seed i64) (param $n i32) (result i64)
    (local $i i32) (local $x i64) (local $min i64) (local $max i64) (local $acc i32) (local $y i32)
    (loop $fill
      (local.set $seed (i64.add (i64.mul (local.get $seed) (i64.const 6364136223846793005)) (i64.const 1442695040888963407)))
      (i64.store (i32.shl (local.get $i) (i32.const 3)) (local.get $seed))
      (local.set $i (i32.add (local.get $i) (i32.const 1)))
      (br_if $fill (i32.lt_u (local.get $i) (local.get $n))))
    (local.set $min (i64.const -1))
    (local.set $max (i64.const 0x8000000000000000))
    (local.set $i (i32.const 0))
    (loop $scan
      (local.set $x (i64.load (i32.shl (local.get $i) (i32.const 3))))
      (local.set $min (select (local.get $x) (local.get $min) (i64.lt_u (local.get $x) (local.get $min))))
      (local.set $max (select (local.get $x) (local.get $max) (i64.gt_s (local.get $x) (local.get $max))))
      (local.set $y (i32.wrap_i64 (local.get $x)))
      (local.set $acc (i32.add (local.get $acc) (select (local.get $y) (i32.const -7) (i32.lt_s (local.get $y) (i32.const 0)))))
      (local.set $i (i32.add (local.get $i) (i32.const 1)))
      (br_if $scan (i32.lt_u (local.get $i) (local.get $n))))
    (i64.add (i64.xor (local.get $min) (i64.rotl (local.get $max) (i64.const 17))) (i64.extend_i32_u (local.get $acc))))
  ;; A select on the loop's counter: predictable, left as ?:.
  (func (export "counter") (param $n i32) (result i32)
    (local $i i32) (local $s i32)
    (loop $l
      (local.set $s (i32.add (local.get $s) (select (local.get $i) (i32.const 100) (i32.lt_u (local.get $i) (i32.const 100)))))
      (local.set $i (i32.add (local.get $i) (i32.const 1)))
      (br_if $l (i32.lt_u (local.get $i) (local.get $n))))
    (local.get $s)))
