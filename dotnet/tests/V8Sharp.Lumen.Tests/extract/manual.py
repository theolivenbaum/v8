"""The reviewed part of the extraction: which tests of lumen's host crates are
really about the engine, and why the others are not taken."""
import re

LUMEN_RUNTIME = 'lumen-runtime/tests/capture_stack_trace.rs'

# Host-crate tests whose JavaScript needs nothing but the engine and console.log: every
# JavaScript literal of these tests is taken as one script of its own.
ENGINE_TESTS_IN_HOST_CRATES = {
    'lumen-cli/tests/front_delete.rs::front_delete',
    'lumen-cli/tests/error_stack.rs::ordinary_errors_use_the_prepare_stack_trace_hook_on_first_read',
    'lumen-cli/tests/error_stack.rs::ordinary_errors_capture_the_limit_before_the_formatter_is_read',
    'lumen-cli/tests/error_stack.rs::frame_delimiters_in_names_do_not_create_extra_callsites',
    'lumen-cli/tests/error_stack.rs::class_method_frames_include_the_declaring_class',
    'lumen-cli/tests/async_stack.rs::async_stack',
    'lumen-cli/tests/async_stack.rs::async_frames_share_the_stack_trace_limit',
    'lumen-cli/tests/tiers.rs::jit_selection_respects_build_default_environment_and_cli',
}

# What a crate's tests are about when the test itself names no API.
CRATE_REASONS = {
    'lumen-cli': 'runs the lumen command line (processes, package manager, files)',
    'lumen-fs': 'file system host',
    'lumen-host': 'embedding layer in Rust (event loop, handles, sockets)',
    'lumen-node': 'Rust side of the Node modules',
    'lumen-repl': 'line editor of the REPL',
    'lumen-runtime': 'Node/Bun/web runtime API',
    'lumen-timers': 'timer queue in Rust',
    'lumen-tls': 'TLS host',
    'lumen-typescript': 'TypeScript stripping, which V8 has no counterpart for',
    'lumen-web': 'web platform API',
}

# The host APIs looked for in a test's strings, to say what makes it a host test.
APIS = re.compile(
    r'''node:[\w/]+|bun:[\w/]+|require\(['"]([\w/]+)['"]\)|\b(?:process|Bun|Buffer|Worker|WebSocket|URLPattern|URL|URLSearchParams'''
    r'''|TextDecoder|TextEncoder|fetch|Request|Response|Headers|FormData|Blob|File|AbortController|AbortSignal|EventTarget|Event'''
    r'''|MessageChannel|BroadcastChannel|ReadableStream|WritableStream|TransformStream|CompressionStream|DecompressionStream'''
    r'''|crypto|performance|structuredClone|setTimeout|setInterval|setImmediate|queueMicrotask|atob|btoa|navigator|localStorage'''
    r'''|HTMLRewriter|module\.exports|__dirname|__filename|import\.meta\.\w+|Intl|toLocale\w*|onerror|EventSource|Lumen)\b''')


def host_apis(test):
    found = []
    for value, _, _ in test.literals:
        for m in APIS.finditer(value):
            name = 'node:' + m.group(1) if m.group(1) else m.group(0)
            if name not in found:
                found.append(name)
    return found


# Tests of ahead-of-time compiled applications and of the module loader, each a list of
# ("name.mjs", source) pairs with nothing but ECMAScript inside. The first literal of the test
# names the entry module.
_STANDALONE = 'lumen-cli/tests/standalone.rs::'
MODULE_TESTS_IN_HOST_CRATES = {_STANDALONE + name for name in (
    'native_async_classes_generators_and_complex_bindings', 'literal_imports_stay_lazy_and_share_the_module_cache',
    'linked_function_uses_its_compiled_entry_and_rejects_missing_code',
    'native_selects_numeric_and_local_paths_conservatively', 'native_numeric_guards_slots_and_property_descriptors',
    'native_field_guards_and_linked_numbers', 'native_field_loop_requires_an_isolated_call',
    'native_field_loops_preserve_observable_operations', 'linked_local_entries_keep_dynamic_calls_on_full_path',
    'native_polymorphic_calls_keep_this_and_argument_order', 'native_inlines_only_effect_free_numeric_methods',
    'native_inline_guards_follow_live_shapes_and_methods',
    'indexed_numeric_loop_requires_one_receiver_read_and_pure_arithmetic',
    'native_indexed_calls_handle_misses_without_replaying_effects')}

ENGINE_TESTS_IN_HOST_CRATES |= {f'{LUMEN_RUNTIME}::{name}' for name in (
    'explicit_capture_snapshots_callers_before_formatting', 'cutoff_matches_identity_before_applying_limit',
    'omitted_or_non_function_cutoff_keeps_the_direct_caller', 'recursive_cutoff_uses_the_innermost_match_and_numeric_limit',
    'capture_and_default_formatting_ignore_overridden_array_methods')}


def _module(data):
    return 'new WebAssembly.Module(new Uint8Array([%s]))' % ','.join(map(str, data))


_ADD = bytes([0, 0x61, 0x73, 0x6d, 1, 0, 0, 0, 1, 7, 1, 0x60, 2, 0x7f, 0x7f, 1, 0x7f, 3, 2, 1, 0, 7, 7, 1, 3]) + b'add' + \
    bytes([0, 0, 10, 9, 1, 7, 0, 0x20, 0, 0x20, 1, 0x6a, 11])
_FAC = bytes([0, 0x61, 0x73, 0x6d, 1, 0, 0, 0, 1, 6, 1, 0x60, 1, 0x7e, 1, 0x7e, 3, 2, 1, 0, 7, 7, 1, 3]) + b'fac' + \
    bytes([0, 0, 10, 0x17, 1, 0x15, 0, 0x20, 0, 0x50, 4, 0x7e, 0x42, 1, 5, 0x20, 0, 0x20, 0, 0x42, 1, 0x7d, 0x10, 0, 0x7e, 11, 11])
_WASM = 'lumen-web/src/wasm/mod.rs::'

# Tests written in Rust against an engine interface, restated in JavaScript by hand.
SESSIONS = {
    _WASM + 'runs_add': [[f"var add=new WebAssembly.Instance({_module(_ADD)}).exports.add; [add(2,3),add(-10,4)].join()"]],
    _WASM + 'runs_recursion_and_control_flow':
        [[f"var fac=new WebAssembly.Instance({_module(_FAC)}).exports.fac; [fac(5n),fac(10n)].join()"]],
    _WASM + 'two_instances_share_one_store':
        [[f"var m={_module(_ADD)},a=new WebAssembly.Instance(m).exports.add,b=new WebAssembly.Instance(m).exports.add;"
          " [a!==b,a(1,2),b(40,2)].join()"]],
    _WASM + 'validate_accepts_and_rejects':
        [["[%s].map(b=>WebAssembly.validate(new Uint8Array(b))).join()" % ','.join(
            str(list(b)) for b in (_ADD, b'not wasm', bytes([0, 0x61, 0x73, 0x6d, 2, 0, 0, 0])))]],
}

# Engine tests one of whose sources can not be known from the repository.
UNRESOLVED = {
    'lumen/src/snapshot.rs::roundtrip_real_web_glue': 'parses the glue scripts of lumen-web, which are web platform code',
    'lumen/src/tests.rs::scratch_eval_file': 'runs a file named by an environment variable',
}

# Engine tests without an entry for a reason other than having no JavaScript.
INTERNAL = {
    'lumen/src/compile_cache.rs::corrupt_missing_or_unwritable_entries_fall_back_to_source':
        'corrupts files of the compile cache; the source is 1+2',
    'lumen/src/compile_cache.rs::cache_rejects_shared_directory_and_shared_entries':
        'permissions of the compile cache; the source is 2',
}
