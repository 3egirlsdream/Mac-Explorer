; Windows ARM64 (AAPCS64) native trampoline for WAMR 2.4.6.
; With _WIN32 + BUILD_TARGET_AARCH64 (SIMD disabled), WAMR's
; wasm_runtime_invoke_native packs arguments as:
;   argv[0..3]  -> d0..d3  (MAX_REG_FLOATS = 4)
;   argv[4..7]  -> x0..x3  (MAX_REG_INTS = 4, argv[4] = exec_env)
;   argv[8..]   -> remaining arguments (n_stacks 8-byte slots)
; Windows ARM64 AAPCS64 passes integer/pointer args in x0..x7 and spills
; args 8+ onto the stack, so stacks[0..3] go into x4..x7 (and d4..d7) and
; stacks[4..] are copied onto 16-byte-aligned stack space.
;
; Prototype: void invokeNative(void (*func)(void), uint64 *argv, uint64 n_stacks)

    AREA |.text|, CODE, READONLY, ALIGN=2
    EXPORT invokeNative

invokeNative PROC
    stp     x29, x30, [sp, #-0x40]!
    mov     x29, sp
    stp     x19, x20, [sp, #0x10]
    stp     x21, x22, [sp, #0x20]
    stp     x23, x24, [sp, #0x30]

    mov     x19, x0              ; target native function
    mov     x20, x1              ; argv
    mov     x21, x2              ; n_stacks
    mov     x22, sp              ; saved aligned sp

    ; Load d0..d3 from argv[0..3]
    ldp     d0, d1, [x20], #16
    ldp     d2, d3, [x20], #16

    ; Load x0..x3 from argv[4..7] (x0 = exec_env)
    ldp     x0, x1, [x20], #16
    ldp     x2, x3, [x20], #16

    ; Load up to 4 remaining slots into x4..x7 (and d4..d7)
    cbz     x21, call_func
    ldr     x4, [x20]
    ldr     d4, [x20], #8
    subs    x21, x21, #1
    beq     call_func

    ldr     x5, [x20]
    ldr     d5, [x20], #8
    subs    x21, x21, #1
    beq     call_func

    ldr     x6, [x20]
    ldr     d6, [x20], #8
    subs    x21, x21, #1
    beq     call_func

    ldr     x7, [x20]
    ldr     d7, [x20], #8
    subs    x21, x21, #1
    beq     call_func

    ; Copy remaining stack args to 16-byte-aligned stack space
    lsl     x23, x21, #3
    add     x23, x23, #15
    bic     x23, x23, #15
    sub     sp, sp, x23
    mov     x23, sp

copy_stack
    cbz     x21, call_func
    ldr     x24, [x20], #8
    str     x24, [x23], #8
    sub     x21, x21, #1
    b       copy_stack

call_func
    blr     x19
    mov     sp, x22

    ldp     x23, x24, [sp, #0x30]
    ldp     x21, x22, [sp, #0x20]
    ldp     x19, x20, [sp, #0x10]
    ldp     x29, x30, [sp], #0x40
    ret
    ENDP
    END
