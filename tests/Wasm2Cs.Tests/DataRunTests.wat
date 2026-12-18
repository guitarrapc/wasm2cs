;; Active data segments written by runs of W.InitActiveRun (DataRunTests.cs).
(module
  (memory (export "mem") 1)
  (data (i32.const 0) "a")
  (data (i32.const 1) "bc")
  (data (i32.const 3) "")
  (data (i32.const 3) "def")
  (data (i32.const 1) "X")           ;; overwrites b: segments are written in order
  (data $active (i32.const 100) "ghij")
  (data $passive "PQRS")
  (data (i32.const 200) "k")
  (data (i32.const 201) "l")
  (data (i32.const 202) "m")
  (data (i32.const 65535) "n")
  (data $passive2 "Z")
  (data (i32.const 300) "o")         ;; three segments: no run
  (data (i32.const 301) "p")
  (data (i32.const 302) "q")
  (func (export "load8") (param i32) (result i32) (i32.load8_u (local.get 0)))
  (func (export "initPassive") (param i32 i32 i32) (memory.init $passive (local.get 0) (local.get 1) (local.get 2)))
  (func (export "initActive") (param i32) (memory.init $active (i32.const 0) (i32.const 0) (local.get 0)))
  (func (export "dropActive") (data.drop $active)))
