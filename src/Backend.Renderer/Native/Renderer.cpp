// Only the child process uses this adapter. The browser continues to use P/Invoke.
#include "include/capi/cef_app_capi.h"
#include "include/capi/cef_parser_capi.h"
#include "include/cef_version.h"
#include "Scripts.h"
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#ifdef _WIN32
#include <windows.h>
#else
#include <unistd.h>
#endif

namespace {
using Text = std::u16string;
using Value = cef_v8_value_t;
using Frame = cef_frame_t;
using Context = cef_v8_context_t;
using Browser = cef_browser_t;
using List = cef_list_value_t;
using Message = cef_process_message_t;
using Handler = cef_render_process_handler_t;
using Key = std::pair<int, Text>;

template<class T> void release(T* p) {
    if (p) p->base.release(&p->base);
}
template<class T> T* retain(T* p) {
    p->base.add_ref(&p->base);
    return p;
}

// CEF owns the reference passed to each C API method, including arguments.
template<class T> struct Callback : T {
    std::atomic<int> refs{1};
    static Callback* from(cef_base_ref_counted_t* p) {
        return static_cast<Callback*>(reinterpret_cast<T*>(p));
    }
    Callback() : T{} {
        auto& b = this->base;
        b.size = sizeof(T);
        b.add_ref = [](auto p) { ++from(p)->refs; };
        b.release = [](auto p) {
            if (--from(p)->refs) return 0;
            delete from(p);
            return 1;
        };
        b.has_one_ref = [](auto p) -> int { return from(p)->refs == 1; };
        b.has_at_least_one_ref = [](auto p) -> int { return from(p)->refs > 0; };
    }
};

cef_string_t borrow(const Text& text) {
    return {const_cast<char16_t*>(text.data()), text.size(), nullptr};
}
Text take(cef_string_userfree_t s) {
    if (!s) return {};
    Text value = s->str ? Text(s->str, s->length) : Text();
    cef_string_userfree_utf16_free(s);
    return value;
}
Text number(int value) {
    auto s = std::to_string(value);
    return Text(s.begin(), s.end());
}
Value* string(const Text& text) {
    auto s = borrow(text);
    return cef_v8_value_create_string(&s);
}
void put(List* list, size_t index, const Text& text) {
    auto s = borrow(text);
    list->set_string(list, index, &s);
}
Text get(List* list, size_t index) { return take(list->get_string(list, index)); }
Text json(cef_value_t* value) { return take(cef_write_json(value, JSON_WRITER_DEFAULT)); }
Text serialize(List* list) {
    auto value = cef_value_create();
    value->set_list(value, list);
    return json(value);
}
int pid() {
#ifdef _WIN32
    return GetCurrentProcessId();
#else
    return getpid();
#endif
}

struct Binding {
    Text config = u"[true,\"\",[0]]";
    std::map<Text,Text> cache;
    bool focusedNodeChanged = false;
    int live = 0;
};
struct World {
    Context* context;
    Value* receive;
    Text generation;
};
std::map<int, Binding> bindings;
std::map<Key, World> worlds;
Text generation() {
    // Namespace PIDs may repeat across Linux renderers.
    static unsigned long long sequence = std::chrono::steady_clock::now().time_since_epoch().count();
    char token[33];
    snprintf(token, sizeof(token), "%016x%016llx", static_cast<unsigned>(pid()), ++sequence);
    return Text(token, token+32);
}
Key address(Browser* browser, Frame* frame) {
    return {browser->get_identifier(browser), take(frame->get_identifier(frame))};
}

void notify(Frame* frame, const Key& key, const Text& token, int kind, List* payload = nullptr) {
    Text label = kind ? u"Backend.Renderer.Script" : u"Backend.Renderer.Ready";
    auto name = borrow(label);
    auto message = cef_process_message_create(&name);
    auto list = message->get_argument_list(message);
    size_t count = payload ? payload->get_size(payload) : 0;
    list->set_size(list, kind ? 5 + (count ? count - 1 : 0) : 4);
    list->set_int(list, 0, protocol);
    list->set_int(list, 1, kind ? kind : pid());
    list->set_int(list, 2, key.first);
    put(list, 3, key.second);
    if (kind) put(list, 4, token);
    for (size_t i = 1; i < count; ++i) list->set_value(list, i + 4, payload->get_value(payload, i));
    release(list);
    frame->send_process_message(frame, PID_BROWSER, message);
}

int CEF_CALLBACK dispatch(cef_v8_handler_t*, const cef_string_t*, Value* receiver,
                          size_t count, Value* const* args, Value** result, cef_string_t*) {
    auto context = cef_v8_context_get_current_context();
    auto frame = context->get_frame(context);
    auto browser = context->get_browser(context);
    auto key = address(browser, frame);
    auto current = worlds.find(key);
    if (count == 1 && current != worlds.end() && context->is_same(context, retain(current->second.context))) {
        auto data = take(args[0]->get_string_value(args[0]));
        auto text = borrow(data);
        auto value = cef_parse_json(&text, JSON_PARSER_RFC);
        auto list = value ? value->get_list(value) : nullptr;
        if (list && list->get_size(list)) {
            int kind = list->get_int(list, 0);
            if (kind == 0) {
                auto operation = get(list, 1);
                auto name = get(list, 2);
                auto& cache = bindings[key.first].cache;
                if (operation == u"store") cache[name] = get(list, 3);
                if (operation == u"cached") *result = string(cache.count(name) ? cache.at(name) : u"null");
                if (operation == u"has") *result = cef_v8_value_create_bool(cache.count(name) != 0);
                if (operation == u"remove") *result = cef_v8_value_create_bool(cache.erase(name) != 0);
            } else if (kind == 4 || kind == 7 || kind == 9 || kind == 10 || kind == 15) {
                notify(frame, key, current->second.generation, kind, list);
            }
        }
        release(list);
        release(value);
    }
    release(frame);
    release(browser);
    release(context);
    release(receiver);
    for (size_t i = 0; i < count; ++i) release(args[i]);
    return 1;
}

void CEF_CALLBACK created(Handler*, Browser* browser, cef_dictionary_value_t* extra) {
    auto& binding = bindings[browser->get_identifier(browser)];
    ++binding.live;
    Text field = u"Backend.ScriptBinding";
    auto name = borrow(field);
    if (extra && extra->has_key(extra, &name)) binding.config = json(extra->get_value(extra, &name));
    Text focusField = u"Backend.FocusedNodeChanged";
    auto focus = borrow(focusField);
    if (extra && extra->has_key(extra, &focus)) binding.focusedNodeChanged = extra->get_bool(extra, &focus) != 0;
    release(extra);
    release(browser);
}
void CEF_CALLBACK destroyed(Handler*, Browser* browser) {
    int id = browser->get_identifier(browser);
    if (--bindings[id].live == 0) bindings.erase(id);
    release(browser);
}

void discard(std::map<Key, World>::iterator entry) {
    release(entry->second.receive);
    release(entry->second.context);
    worlds.erase(entry);
}
void CEF_CALLBACK opened(Handler*, Browser* browser, Frame* frame, Context* context) {
    auto main = frame->get_v8_context(frame);
    if (main && context->is_same(context, main)) {
        auto key = address(browser, frame);
        auto previous = worlds.find(key);
        if (previous != worlds.end()) discard(previous);
        auto& world = worlds.emplace(key, World{retain(context), nullptr, generation()}).first->second;
        static const Text source = Text(u"(function(send,settings,pid){return ") + contextScript +
                                   u"(send,settings,pid," + bindingScript + u")})";
        auto code = borrow(source);
        Value* factory = nullptr;
        cef_v8_exception_t* error = nullptr;
        if (context->eval(context, &code, nullptr, 1, &factory, &error) && factory) {
            auto bridge = new Callback<cef_v8_handler_t>();
            bridge->execute = dispatch;
            Text label = u"dispatch";
            auto name = borrow(label);
            Value* args[] = {cef_v8_value_create_function(&name, bridge),
                             string(bindings[key.first].config), cef_v8_value_create_int(pid())};
            world.receive = factory->execute_function(factory, nullptr, 3, args);
            if (world.receive) {
                notify(frame, key, world.generation, 1);
                if (frame->is_main(frame)) notify(frame, key, world.generation, 0);
            }
        }
        release(error);
        release(factory);
    }
    release(context);
    release(frame);
    release(browser);
}
void CEF_CALLBACK uncaught(Handler*, Browser* browser, Frame* frame, Context* context,
                           cef_v8_exception_t* error, cef_v8_stack_trace_t* trace) {
    auto key = address(browser, frame);
    auto world = worlds.find(key);
    if (world != worlds.end() && context->is_same(context, retain(world->second.context))) {
        auto payload = cef_list_value_create();
        int count = trace ? trace->get_frame_count(trace) : 0;
        payload->set_size(payload, 2 + 4 * count);
        put(payload, 1, take(error->get_message(error)));
        for (int i = 0; i < count; ++i) {
            auto item = trace->get_frame(trace, i);
            put(payload, 2 + 4 * i, take(item->get_function_name(item)));
            payload->set_int(payload, 3 + 4 * i, item->get_line_number(item));
            payload->set_int(payload, 4 + 4 * i, item->get_column(item));
            put(payload, 5 + 4 * i, take(item->get_script_name_or_source_url(item)));
            release(item);
        }
        notify(frame, key, world->second.generation, 14, payload);
        release(payload);
    }
    release(trace);
    release(error);
    release(context);
    release(frame);
    release(browser);
}
void CEF_CALLBACK focused(Handler*, Browser* browser, Frame* frame, cef_domnode_t* node) {
    auto binding = bindings.find(browser->get_identifier(browser));
    if (binding != bindings.end() && binding->second.focusedNodeChanged && frame) {
        auto key = address(browser, frame);
        auto world = worlds.find(key);
        if (world != worlds.end() && world->second.receive) {
            // Mirror ScriptMessageKind.FocusedNode. notify skips the payload's first slot.
            auto payload = cef_list_value_create();
            auto attributes = cef_string_map_alloc();
            Text tag;
            if (node && node->is_element(node)) {
                tag = take(node->get_element_tag_name(node));
                node->get_element_attributes(node, attributes);
            }
            auto count = cef_string_map_size(attributes);
            payload->set_size(payload, 2 + 2 * count);
            put(payload, 1, tag);
            for (size_t i = 0; i < count; ++i) {
                cef_string_t name{}, value{};
                cef_string_map_key(attributes, i, &name);
                cef_string_map_value(attributes, i, &value);
                payload->set_string(payload, 2 + 2 * i, &name);
                payload->set_string(payload, 3 + 2 * i, &value);
                cef_string_clear(&name);
                cef_string_clear(&value);
            }
            cef_string_map_free(attributes);
            notify(frame, key, world->second.generation, 13, payload);
            release(payload);
        }
    }
    release(node);
    release(frame);
    release(browser);
}
void CEF_CALLBACK closed(Handler*, Browser* browser, Frame* frame, Context* context) {
    auto key = address(browser, frame);
    auto it = worlds.find(key);
    if (it != worlds.end() && context->is_same(context, retain(it->second.context))) {
        notify(frame, key, it->second.generation, 2);
        discard(it);
    }
    release(context);
    release(frame);
    release(browser);
}

void deliver(Value* receive, int kind, const Text& id, Value* value = nullptr, bool failed = false) {
    Value* args[] = {cef_v8_value_create_int(kind), string(id), value ? value : cef_v8_value_create_null(),
                     cef_v8_value_create_bool(failed)};
    release(receive->execute_function(receive, nullptr, 4, args));
}
void handle(Frame* frame, const Key& key, List* list) {
    auto found = worlds.find(key);
    if (found == worlds.end() || !found->second.receive || list->get_size(list) < 5 ||
        list->get_int(list, 0) != protocol || list->get_int(list, 2) != key.first || get(list, 3) != key.second) return;
    auto& world = found->second;
    int kind = list->get_int(list, 1);
    if (kind == 5) {
        notify(frame, key, world.generation, 1);
        return;
    }
    if (world.generation != get(list, 4) || list->get_size(list) < 6) return;
    auto ctx = world.context;
    if (!ctx->enter(ctx)) return;
    auto id = get(list, 5);
    if (kind == 3 && list->get_size(list) == 9) {
        deliver(world.receive, 3, id);
        auto source = get(list, 6), resource = get(list, 7);
        auto script = borrow(source), url = borrow(resource);
        Value* result = nullptr;
        cef_v8_exception_t* error = nullptr;
        if (ctx->eval(ctx, &script, &url, list->get_int(list, 8), &result, &error)) {
            deliver(world.receive, 4, id, result);
        } else {
            Text reason = error ? take(error->get_message(error)) + u"\n@ " +
                take(error->get_script_resource_name(error)) + u":" + number(error->get_line_number(error)) +
                u":" + number(error->get_start_column(error)) : u"Exception occured but the Cef V8 exception is null";
            deliver(world.receive, 4, id, string(reason), true);
            release(result);
        }
        release(error);
    } else if (kind == 8 && list->get_size(list) == 8) {
        deliver(world.receive, kind, id, string(json(list->get_value(list, 7))), !list->get_bool(list, 6));
    } else if (kind == 11 && list->get_size(list) == 8) {
        auto data = cef_list_value_create();
        data->set_size(data, 2);
        for (int i = 0; i < 2; ++i) data->set_value(data, i, list->get_value(list, i+6));
        deliver(world.receive, kind, id, string(serialize(data)));
    } else if (kind == 6 || kind == 12) {
        deliver(world.receive, kind, id);
    }
    ctx->exit(ctx);
}
int CEF_CALLBACK received(Handler*, Browser* browser, Frame* frame, cef_process_id_t source, Message* message) {
    bool match = source == PID_BROWSER && take(message->get_name(message)) == u"Backend.Renderer.Script";
    if (match) {
        auto list = message->get_argument_list(message);
        if (list) handle(frame, address(browser, frame), list);
        release(list);
    }
    release(message);
    release(frame);
    release(browser);
    return match;
}

Handler* CEF_CALLBACK renderer(cef_app_t*) {
    auto handler = new Callback<Handler>();
    handler->on_browser_created = created;
    handler->on_browser_destroyed = destroyed;
    handler->on_context_created = opened;
    handler->on_uncaught_exception = uncaught;
    handler->on_focused_node_changed = focused;
    handler->on_context_released = closed;
    handler->on_process_message_received = received;
    return handler;
}

void CEF_CALLBACK schemes(cef_app_t*, cef_scheme_registrar_t* registrar) {
    auto cmd = cef_command_line_get_global();
    Text arg = u"cef-pinvoke-custom-schemes";
    auto name = borrow(arg);
    auto items = take(cmd->get_switch_value(cmd, &name));
    release(cmd);
    while (!items.empty()) {
        auto separator = items.find(u':');
        if (separator == Text::npos) return;
        auto scheme = items.substr(0, separator);
        auto text = borrow(scheme);
        items.erase(0, separator+1);
        auto end = items.find(u',');
        int flags = 0;
        for (auto digit : items.substr(0, end)) {
            if (digit < u'0' || digit > u'9' || flags > 127) return;
            flags = flags * 10 + digit - u'0';
        }
        registrar->add_custom_scheme(registrar, &text, flags);
        if (end == Text::npos) break;
        items.erase(0, end+1);
    }
}
} // namespace

#ifdef _WIN32
int ExecuteChild(void* info) {
    cef_main_args_t args{GetModuleHandleW(nullptr)};
#else
int main(int argc, char** argv) {
    cef_main_args_t args{argc, argv};
    void* info = nullptr;
#endif
    auto hash = cef_api_hash(CEF_API_VERSION, 0);
    auto commit = cef_api_hash(CEF_API_VERSION, 2);
    if (!hash || !commit || strcmp(hash, CEF_API_HASH_PLATFORM) || strcmp(commit, CEF_COMMIT_HASH)) {
        fprintf(stderr, "CEF API %d mismatch. Expected %s, got %s.\n", CEF_API_VERSION,
                CEF_API_HASH_PLATFORM, hash ? hash : "none");
        return 1;
    }
    auto app = new Callback<cef_app_t>();
    app->get_render_process_handler = renderer;
    app->on_register_custom_schemes = schemes;
    int code = cef_execute_process(&args, app, info);
    return code < 0 ? 1 : code;
}
