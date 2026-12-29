// Linked into the runtime of an AOT build (see Typebeat.Play.csproj).
//
// Interpreted code calls a compiled method through a wrapper for that method's signature. The AOT compiler does not make one for
// every signature, and the runtime only finds out when it makes the call, where it aborts ("Assertion at interp.c") and takes the
// game down with it. A profile that is older than the game leaves more of the game interpreted, so any change to the game can run
// into this. The interpreter asks this function whether it may call the compiled code at all: when the wrapper is missing the
// answer is no, and the method is interpreted like its caller. That needs its IL, so WasmStripILAfterAOT is off.
#include <stdalign.h>
#include <stddef.h>

typedef struct _MonoClass MonoClass;
typedef struct _MonoMethod MonoMethod;
typedef struct _MonoMethodSignature MonoMethodSignature;
typedef union { alignas(8) char space[256]; } Error; // At least as large as the runtime's MonoError.

// MONO_AOT_METHOD_FLAG_GSHAREDVT_VARIABLE in aot-runtime.h: called without a wrapper.
enum { takes_any_signature = 2 };

extern int __real_mono_jit_call_can_be_supported_by_interp(MonoMethod *method, MonoMethodSignature *sig, int llvm_only);
extern MonoClass *mono_method_get_class(MonoMethod *method);
extern int mono_class_init_internal(MonoClass *klass);
extern void *mono_aot_get_method(MonoMethod *method, Error *error);
extern int mono_aot_get_method_flags(void *code);
extern MonoMethod *mini_get_gsharedvt_out_sig_wrapper(MonoMethodSignature *sig);
extern void *mono_jit_compile_method_jit_only(MonoMethod *method, Error *error);
extern void mono_error_init(Error *error);
extern void mono_error_cleanup(Error *error);

int __wrap_mono_jit_call_can_be_supported_by_interp(MonoMethod *method, MonoMethodSignature *sig, int llvm_only)
{
    if (!__real_mono_jit_call_can_be_supported_by_interp(method, sig, llvm_only))
        return 0;

    // Looking for compiled code needs the class set up.
    mono_class_init_internal(mono_method_get_class(method));

    Error error;
    mono_error_init(&error);
    void *code = mono_aot_get_method(method, &error);
    mono_error_cleanup(&error);

    // Not compiled: the runtime comes to the same answer by itself.
    if (!code)
        return 1;

    if (mono_aot_get_method_flags(code) & takes_any_signature)
        return 1;

    mono_error_init(&error);
    void *wrapper = mono_jit_compile_method_jit_only(mini_get_gsharedvt_out_sig_wrapper(sig), &error);
    mono_error_cleanup(&error);
    return wrapper != NULL;
}
