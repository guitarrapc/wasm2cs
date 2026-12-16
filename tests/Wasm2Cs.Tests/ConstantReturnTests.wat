(module
  (global $n (mut i32) (i32.const 0))
  ;; Only ever returns 1: once with return, once falling off its end, once by a branch to its label.
  (func $unwind (param i32) (result i32)
    global.get $n
    i32.const 1
    i32.add
    global.set $n
    local.get 0
    i32.const 2
    i32.eq
    if
      i32.const 1
      br 1
    end
    local.get 0
    if
      i32.const 1
      return
    end
    i32.const 1)
  ;; Returns 0 or 1.
  (func $mixed (param i32) (result i32)
    local.get 0
    if
      i32.const 1
      return
    end
    i32.const 0)
  ;; br_if to its label: the constant before it is the condition, the value is the parameter.
  (func $brif (param i32) (result i32)
    local.get 0
    i32.const 1
    br_if 0
    drop
    i32.const 1)
  ;; Go's shape: the result decides between unwinding and going on.
  (func (export "caller") (param i32) (result i32)
    (local i32)
    local.get 0
    call $unwind
    local.set 1
    local.get 1
    if
      i32.const 7
      return
    end
    i32.const 3)
  (func (export "mixed") (param i32) (result i32)
    local.get 0
    call $mixed
    if (result i32)
      i32.const 7
    else
      i32.const 3
    end)
  (func (export "brif") (param i32) (result i32)
    local.get 0
    call $brif)
  (func (export "count") (result i32)
    global.get $n))
