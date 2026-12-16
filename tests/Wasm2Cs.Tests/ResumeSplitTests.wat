(module
  ;; Go's shape: a loop that starts with a br_table on the first parameter. Entry 0 starts from
  ;; the top; entries 1 and 2 land in the middle of the loop (1 -> 2 -> 1 ...), 3 at its end.
  (func $f (export "f") (param $pc i32) (param $n i32) (result i32) (local $acc i32)
    (loop $top
      (block $b3
        (block $b2
          (block $b1
            (block $b0
              (br_table $b0 $b1 $b2 $b3 (local.get $pc)))
            ;; 0: start
            (local.set $acc (i32.const 1))
            (local.set $pc (i32.const 1))
            (br $top))
          ;; 1: the loop's test
          (if (i32.eqz (local.get $n))
            (then (local.set $pc (i32.const 3)) (br $top)))
          (local.set $pc (i32.const 2))
          (br $top))
        ;; 2: the loop's body
        (local.set $acc (i32.add (i32.mul (local.get $acc) (i32.const 3)) (local.get $n)))
        (local.set $n (i32.sub (local.get $n) (i32.const 1)))
        (local.set $pc (i32.const 1))
        (br $top)))
    ;; 3 (and out-of-range entries): the result
    (local.get $acc)))
