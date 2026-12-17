(module
  (memory 1)
  (data (i32.const 0) "\01\23\45\67\89\ab\cd\ef\fe\dc\ba\98\76\54\32\10\11\22\33\44\55\66\77\88\99\aa\bb\cc\dd\ee\ff\00")
  (data (i32.const 65520) "\f0\f1\f2\f3\f4\f5\f6\f7\f8\f9\fa\fb\fc\fd\fe\ff")
  ;; rotr(x & M, 8) | (rotl(x, 8) & M)
  (func (export "swap") (param i32) (result i32)
    (i32.or
      (i32.rotr (i32.and (local.get 0) (i32.const 0x00ff00ff)) (i32.const 8))
      (i32.and (i32.rotl (local.get 0) (i32.const 8)) (i32.const 0x00ff00ff))))
  ;; Other order, rotl 24 / rotr 24, mask first, x set by a tee in the operand evaluated first.
  (func (export "swaptee") (param i32) (result i32) (local i32)
    (i32.add
      (i32.or
        (i32.and (i32.const 0x00ff00ff) (i32.rotr (local.tee 1 (i32.mul (local.get 0) (i32.const 3))) (i32.const 24)))
        (i32.rotl (i32.and (i32.const 0x00ff00ff) (local.get 1)) (i32.const 24)))
      (local.get 1)))
  ;; Not a swap: different locals.
  (func (export "notswap") (param i32 i32) (result i32)
    (i32.or
      (i32.rotr (i32.and (local.get 0) (i32.const 0x00ff00ff)) (i32.const 8))
      (i32.and (i32.rotl (local.get 1) (i32.const 8)) (i32.const 0x00ff00ff))))
  ;; Bytes at p + c (i32.add wraps): one load unless the bytes wrap.
  (func (export "le32add") (param i32) (result i32)
    (i32.or
      (i32.or
        (i32.or
          (i32.load8_u (local.get 0))
          (i32.shl (i32.load8_u (i32.add (local.get 0) (i32.const 1))) (i32.const 8)))
        (i32.shl (i32.load8_u (i32.add (local.get 0) (i32.const 2))) (i32.const 16)))
      (i32.shl (i32.load8_u (i32.add (local.get 0) (i32.const 3))) (i32.const 24))))
  ;; Bytes at p - 4 .. p - 1, high byte first, base set by a tee.
  (func (export "le32neg") (param i32) (result i32) (local i32)
    (i32.add
      (i32.or
        (i32.or
          (i32.shl (i32.load8_u (i32.add (local.tee 1 (i32.add (local.get 0) (i32.const 1))) (i32.const -1))) (i32.const 24))
          (i32.shl (i32.load8_u (i32.add (local.get 1) (i32.const -2))) (i32.const 16)))
        (i32.or
          (i32.shl (i32.load8_u (i32.add (local.get 1) (i32.const -3))) (i32.const 8))
          (i32.load8_u (i32.add (local.get 1) (i32.const -4)))))
      (local.get 1)))
  ;; Memarg offsets (no wrap): one load at the lowest offset.
  (func (export "le16off") (param i32) (result i32)
    (i32.or
      (i32.shl (i32.load8_u offset=6 (local.get 0)) (i32.const 8))
      (i32.load8_u offset=5 (local.get 0))))
  ;; i64 from a 16-bit, an 8-bit pair and a 32-bit part.
  (func (export "le64") (param i32) (result i64)
    (i64.or
      (i64.or
        (i64.load16_u offset=1 (local.get 0))
        (i64.or
          (i64.shl (i64.load8_u offset=3 (local.get 0)) (i64.const 16))
          (i64.shl (i64.extend_i32_u (i32.load8_u offset=4 (local.get 0))) (i64.const 24))))
      (i64.shl (i64.load32_u offset=5 (local.get 0)) (i64.const 32))))
  ;; Not one load: a gap at byte 2, and a sign-extended byte.
  (func (export "gap") (param i32) (result i32)
    (i32.or
      (i32.or
        (i32.load8_u (local.get 0))
        (i32.shl (i32.load8_u offset=1 (local.get 0)) (i32.const 8)))
      (i32.shl (i32.load8_u offset=3 (local.get 0)) (i32.const 24))))
  (func (export "signed") (param i32) (result i32)
    (i32.or
      (i32.load8_s (local.get 0))
      (i32.shl (i32.load8_u offset=1 (local.get 0)) (i32.const 8))))
  ;; Not one load: the second byte is p + 2.
  (func (export "skip") (param i32) (result i32)
    (i32.or
      (i32.load8_u (local.get 0))
      (i32.shl (i32.load8_u (i32.add (local.get 0) (i32.const 2))) (i32.const 8))))
)
