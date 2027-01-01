"""Generate the selected managed CEF ABI from Clang's C AST."""

import hashlib
import json
from pathlib import Path
import re
import subprocess


ROOT = Path(__file__).resolve().parent
DISTRIBUTIONS = json.loads((ROOT.parents[1] / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))["cef"]["distributions"]
TARGETS = {rid: entry["triple"] for rid, entry in DISTRIBUTIONS.items()}
RECORDS = (
    "cef_base_ref_counted_t", "cef_base_scoped_t", "cef_string_utf16_t",
    "cef_urlparts_t", "cef_main_args_t", "cef_settings_t", "cef_app_t", "cef_task_t", "cef_task_runner_t",
    "cef_rect_t", "cef_window_info_t", "cef_browser_settings_t", "cef_browser_t",
    "cef_browser_host_t", "cef_frame_t", "cef_client_t", "cef_life_span_handler_t",
    "cef_frame_handler_t", "cef_request_handler_t",
    "cef_render_handler_t", "cef_v8_context_t", "cef_v8_value_t", "cef_v8_handler_t", "cef_v8_exception_t", "cef_basetime_t",
    "cef_v8_stack_trace_t", "cef_v8_stack_frame_t",
    "cef_browser_process_handler_t", "cef_render_process_handler_t", "cef_load_handler_t",
    "cef_process_message_t", "cef_list_value_t", "cef_screen_info_t",
    "cef_command_line_t", "cef_dev_tools_message_observer_t", "cef_dictionary_value_t", "cef_mouse_event_t",
    "cef_scheme_registrar_t", "cef_scheme_handler_factory_t", "cef_resource_handler_t", "cef_request_t", "cef_response_t",
    "cef_preference_observer_t", "cef_resolve_callback_t",
    "cef_preference_manager_t", "cef_request_context_t", "cef_request_context_settings_t", "cef_request_context_handler_t",
    "cef_cookie_t", "cef_cookie_manager_t", "cef_cookie_visitor_t", "cef_string_visitor_t", "cef_domnode_t",
    "cef_completion_callback_t", "cef_set_cookie_callback_t", "cef_delete_cookies_callback_t",
    "cef_callback_t", "cef_resource_request_handler_t", "cef_cookie_access_filter_t", "cef_response_filter_t",
    "cef_resource_read_callback_t", "cef_resource_skip_callback_t",
    "cef_download_handler_t", "cef_download_item_t", "cef_before_download_callback_t", "cef_download_item_callback_t",
    "cef_value_t", "cef_accessibility_handler_t", "cef_popup_features_t",
    "cef_find_handler_t", "cef_pdf_print_callback_t", "cef_pdf_print_settings_t",
    "cef_context_menu_handler_t", "cef_context_menu_params_t", "cef_menu_model_t",
    "cef_run_context_menu_callback_t", "cef_image_t",
    "cef_dialog_handler_t", "cef_file_dialog_callback_t", "cef_run_file_dialog_callback_t",
    "cef_jsdialog_handler_t", "cef_jsdialog_callback_t", "cef_permission_handler_t",
    "cef_media_access_callback_t", "cef_permission_prompt_callback_t",
    "cef_drag_data_t", "cef_drag_handler_t", "cef_draggable_region_t", "cef_write_handler_t",
    "cef_focus_handler_t", "cef_keyboard_handler_t", "cef_touch_event_t",
    "cef_audio_handler_t", "cef_audio_parameters_t",
    "cef_sslinfo_t", "cef_x509_certificate_t", "cef_binary_value_t", "cef_select_client_certificate_callback_t",
)
FUNCTIONS = (
    "cef_drag_data_create", "cef_stream_writer_create_for_handler",
    "cef_api_hash", "cef_api_version", "cef_version_info", "cef_execute_process",
    "cef_initialize", "cef_get_exit_code", "cef_shutdown", "cef_do_message_loop_work",
    "cef_run_message_loop", "cef_quit_message_loop", "cef_currently_on", "cef_post_task",
    "cef_post_delayed_task", "cef_task_runner_get_for_current_thread", "cef_task_runner_get_for_thread",
    "cef_browser_host_create_browser_sync", "cef_process_message_create",
    "cef_dictionary_value_create", "cef_list_value_create", "cef_value_create",
    "cef_parse_json", "cef_parse_url", "cef_get_mime_type", "cef_get_min_log_level",
    "cef_id_for_command_id_name", "cef_crash_reporting_enabled", "cef_set_crash_key_value",
    "cef_add_cross_origin_whitelist_entry", "cef_remove_cross_origin_whitelist_entry",
    "cef_clear_cross_origin_whitelist",
    "cef_v8_value_create_function", "cef_v8_value_create_object",
    "cef_v8_value_create_null", "cef_v8_value_create_bool", "cef_v8_value_create_int",
    "cef_v8_value_create_double", "cef_v8_value_create_string", "cef_v8_value_create_date",
    "cef_v8_value_create_array", "cef_v8_value_create_array_buffer_with_copy", "cef_v8_value_create_promise",
    "cef_register_scheme_handler_factory",
    "cef_request_context_get_global_context", "cef_request_context_create_context",
    "cef_request_context_cef_create_context_shared",
)
STRING_PREFIXES = (
    "cef_string_list_", "cef_string_map_", "cef_string_multimap_",
)
STRING_FUNCTIONS = (
    "cef_string_utf16_set", "cef_string_utf16_clear",
    "cef_string_userfree_utf16_alloc", "cef_string_userfree_utf16_free",
)
SCALARS = {
    "void": "void", "int": "int", "unsigned int": "uint",
    "char": "byte", "signed char": "sbyte", "unsigned char": "byte",
    "short": "short", "unsigned short": "ushort",
    "long long": "long", "unsigned long long": "ulong",
    "float": "float", "double": "double", "size_t": "nuint",
    "ssize_t": "nint", "intptr_t": "nint", "uintptr_t": "nuint",
    "int8_t": "sbyte", "uint8_t": "byte", "int16_t": "short", "uint16_t": "ushort",
    "int32_t": "int", "uint32_t": "uint", "int64_t": "long", "uint64_t": "ulong",
    "char16_t": "ushort",
}


def run(*command):
    return subprocess.check_output([str(arg) for arg in command], text=True)


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def enum_value(constant, previous):
    expressions = [node for node in constant.get("inner", []) if node["kind"] != "FullComment"]
    if not expressions:
        return previous + 1
    expression = expressions[0]
    while expression["kind"] == "ImplicitCastExpr":
        expression = expression["inner"][0]
    if expression["kind"] != "ConstantExpr":
        raise ValueError(f"Unsupported enum expression for {constant['name']}")
    value = int(expression["value"])
    if constant["type"]["qualType"] == "int" and value > 2147483647:
        value -= 4294967296
    return value


def generate(rid, cef, distribution, output):
    output.mkdir(parents=True, exist_ok=True)
    include = distribution / "include"
    locked = cef["distributions"][rid]
    for name, digest in locked["headersSha256"].items():
        if sha256(include / name) != digest:
            raise ValueError(f"{rid}: header digest mismatch for {name}")

    flags = ["-target", TARGETS[rid], "-std=c11", f"-DCEF_API_VERSION={cef['apiVersion']}"]
    if rid == "osx-arm64":
        flags += ["-isysroot", run("xcrun", "--sdk", "macosx", "--show-sdk-path").strip()]
    clang = ["clang", *flags, "-I", str(distribution)]
    ast = json.loads(run(*clang, "-Xclang", "-ast-dump=json", "-fsyntax-only", ROOT / "inputs.c"))
    declarations = ast["inner"]
    typedefs = {
        node["name"]: node
        for node in declarations if node["kind"] == "TypedefDecl"
    }
    aliases = {name: node["type"]["qualType"] for name, node in typedefs.items()}
    enums = {node["id"]: node for node in declarations if node["kind"] == "EnumDecl"}
    used_enums = {}
    records = {
        node["name"]: node for node in declarations
        if node["kind"] == "RecordDecl" and node.get("name") and node.get("completeDefinition")
    }
    record_types = RECORDS
    if rid.startswith("win-"):
        record_types += ("cef_accelerated_paint_info_common_t", "cef_accelerated_paint_info_t")
    exports = FUNCTIONS
    record_types += ("cef_post_data_t", "cef_post_data_element_t", "cef_urlrequest_t",
                     "cef_urlrequest_client_t", "cef_auth_callback_t")
    exports += ("cef_request_create", "cef_post_data_create", "cef_post_data_element_create", "cef_urlrequest_create")
    record_types += ("cef_navigation_entry_visitor_t", "cef_navigation_entry_t", "cef_key_event_t", "cef_range_t", "cef_composition_underline_t",
                     "cef_display_handler_t", "cef_point_t", "cef_size_t", "cef_cursor_info_t")
    record_names = {aliases[name].removeprefix("struct "): name for name in record_types}
    functions = {
        node["name"]: node for node in declarations if node["kind"] == "FunctionDecl"
    }
    exports = sorted(set(exports + STRING_FUNCTIONS) |
                     {name for name in functions if name.startswith(STRING_PREFIXES)})

    def managed_type(c_type):
        c_type = re.sub(r"\b(const|volatile|restrict)\b", "", c_type).strip()
        if "*" in c_type:
            return "nint"
        if c_type in SCALARS:
            return SCALARS[c_type]
        if c_type in ("long", "unsigned long"):
            return ("int" if c_type == "long" else "uint") if rid.startswith("win-") else (
                "long" if c_type == "long" else "ulong")
        if c_type == "wchar_t":
            return "ushort" if rid.startswith("win-") else "int"
        if c_type.startswith("enum "):
            name = c_type.removeprefix("enum ")
            # Clang may wrap the EnumType in an ElaboratedType.
            node = typedefs[name]
            while "ownedTagDecl" not in node and "decl" not in node:
                node = node["inner"][0]
            enum_id = (node.get("ownedTagDecl") or node["decl"])["id"]
            used_enums[name] = enums[enum_id]
            return name
        if c_type.startswith("struct "):
            return record_names[c_type.removeprefix("struct ")]
        if c_type in aliases:
            return managed_type(aliases[c_type])
        raise ValueError(f"{rid}: unsupported C type {c_type}")

    entries = {}
    managed = []
    signature_checks = []
    for name in record_types:
        c_fields = [
            node for node in records[aliases[name].removeprefix("struct ")]["inner"]
            if node["kind"] != "FullComment" and not node["kind"].endswith("Attr")
        ]
        managed += ["    [StructLayout(LayoutKind.Sequential)]", f"    internal unsafe struct {name}", "    {"]
        entries[f"{name}.sizeof"] = (f"sizeof({name})", f"sizeof({name})")
        entries[f"{name}.alignof"] = (f"_Alignof({name})", f"Alignment<{name}>()")
        for field in c_fields:
            if field["kind"] != "FieldDecl" or field.get("isBitfield"):
                raise ValueError(f"{rid}: unsupported field in {name}")
            member = field["name"]
            c_type = field["type"]["qualType"]
            function = re.fullmatch(r"(.*?)\s*\(\*\)\(([^()]*)\)(?: __attribute__\(\((stdcall)\)\))?", c_type)
            if function:
                result, parameters, convention = function.groups()
                types = [] if parameters in ("", "void") else [managed_type(p) for p in parameters.split(",")]
                types.append(managed_type(result))
                call_conv = "Stdcall" if convention else "Cdecl"
                pointer_type = f"delegate* unmanaged[{call_conv}]<{', '.join(types)}>"
                field_type = "nint"
                managed.append(f"        internal {pointer_type} {member}_fn => ({pointer_type})@{member};")
                signature = f"{result} ({'__stdcall ' if convention else ''}*)({parameters})"
                signature_checks.append(
                    f'_Static_assert(__builtin_types_compatible_p(__typeof__((({name}*)0)->{member}), '
                    f'{signature}), "{name}.{member}");')
            else:
                if "(*" in c_type:
                    raise ValueError(f"{rid}: unsupported function pointer {name}.{member}: {c_type}")
                field_type = managed_type(c_type)
            managed.append(f"        internal {field_type} @{member};")
            entries[f"{name}.{member}"] = (
                f"offsetof({name}, {member})", f"Offset(&value_{name}, &value_{name}.@{member})")
        managed += ["    }", ""]

    imports = []
    for name in exports:
        decl = functions[name]
        result = managed_type(decl["type"]["qualType"].split("(", 1)[0])
        parameter_pairs = [
            (managed_type(p["type"]["qualType"]), "@" + p["name"])
            for p in decl.get("inner", []) if p["kind"] == "ParmVarDecl"
        ]
        parameters = ", ".join(f"{kind} {identifier}" for kind, identifier in parameter_pairs)
        imports += [
            f'        [LibraryImport(LibraryName, EntryPoint = "{name}")]',
            "        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]",
            f"        internal static partial {result} {name}({parameters});",
        ]

    for c_type in ("int", "size_t", "long", "wchar_t", "void*"):
        managed_name = managed_type(c_type)
        entries[f"{c_type}.sizeof"] = (f"sizeof({c_type})", f"sizeof({managed_name})")
        entries[f"{c_type}.alignof"] = (f"_Alignof({c_type})", f"Alignment<{managed_name}>()")

    managed_type("cef_scheme_options_t")
    for name, enum in sorted(used_enums.items()):
        values = {}
        value = -1
        for constant in enum["inner"]:
            if constant["kind"] != "EnumConstantDecl":
                continue
            value = enum_value(constant, value)
            values[constant["name"]] = value
        underlying = "uint" if max(values.values()) > 2147483647 else "int"
        managed += [f"    internal enum {name} : {underlying}", "    {"]
        for member, value in values.items():
            managed.append(f"        {member} = {value},")
            entries[f"{name}.{member}"] = (f"(long long){member}", f"(long){name}.{member}")
        managed += ["    }", ""]
        entries[f"{name}.sizeof"] = (f"sizeof({name})", f"sizeof({name})")
        entries[f"{name}.alignof"] = (f"_Alignof({name})", f"Alignment<{name}>()")

    managed_report = [
        "    internal static unsafe class GeneratedLayout", "    {",
        "        [StructLayout(LayoutKind.Sequential)]",
        "        private struct Aligned<T> where T : unmanaged",
        "        {", "            internal byte Leading;", "            internal T Value;", "        }", "",
        "        private static long Alignment<T>() where T : unmanaged",
        "        {", "            Aligned<T> value = default;", "            return Offset(&value, &value.Value);", "        }", "",
        "        private static long Offset(void* start, void* field) => (byte*)field - (byte*)start;", "",
        "        internal static System.Collections.Generic.Dictionary<string, long> Read()", "        {",
        *[f"            {name} value_{name} = default;" for name in record_types],
        "            return new System.Collections.Generic.Dictionary<string, long>", "            {",
        *[f'                ["{name}"] = {values[1]},' for name, values in sorted(entries.items())],
        "            };", "        }", "    }",
    ]
    lines = [
        "// <auto-generated />", "using System.Runtime.InteropServices;",
        "using System.Runtime.CompilerServices;", "",
        "namespace Backend.Cef.Interop", "{", *managed,
        "    internal static unsafe partial class NativeMethods", "    {",
        '        internal const string LibraryName = "CefSharp.PInvoke.LibCef";',
        f'        internal const string Rid = "{rid}";',
        f'        internal const string CefVersion = "{cef["version"]}";',
        f'        internal const int ApiVersion = {cef["apiVersion"]};',
        f'        internal const string ApiHash = "{locked["apiHash"]}";',
        f'        internal const string CefCommit = "{locked["commit"]}";',
        "        internal static readonly string[] RequiredExports =",
        "        {", *[f'            "{name}",' for name in exports], "        };", "",
        *imports, "    }", "",
        *managed_report, "}", "",
    ]
    (output / "Bindings.g.cs").write_text("\n".join(lines), encoding="utf-8", newline="\r\n")

    native = [
        '#include "inputs.c"', "#include <stddef.h>", "#include <stdio.h>", "",
        *signature_checks, "", "int main(void) {",
        *[f'    printf("{name}=%lld\\n", (long long)({values[0]}));'
          for name, values in sorted(entries.items())],
        "    return 0;", "}", "",
    ]
    (output / "layout.c").write_text("\n".join(native), encoding="utf-8", newline="\n")
    header_digests = {
        path.relative_to(include).as_posix(): sha256(path)
        for path in sorted(include.rglob("*.h"))
    }
    metadata = {
        "rid": rid, "cefVersion": cef["version"], "apiVersion": cef["apiVersion"],
        "distributionSha256": locked["sha256"], "headers": header_digests,
        "clang": run("clang", "--version").splitlines()[0],
        "command": ["clang", *flags, "-I", "<distribution>", "-Xclang", "-ast-dump=json",
                    "-fsyntax-only", "tools/InteropGen/inputs.c"],
    }
    (output / "generation.json").write_text(json.dumps(metadata, indent=2) + "\n", encoding="utf-8", newline="\n")
    return clang
