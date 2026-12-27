#include "include/internal/cef_export.h"
#include "include/capi/cef_browser_capi.h"
#include "include/capi/cef_client_capi.h"
#include "include/capi/cef_render_handler_capi.h"
#include "include/capi/cef_task_capi.h"

#include <stdint.h>
#include <stdatomic.h>
#include <string.h>

#if defined(OS_WIN)
#define PROBE_EXPORT __declspec(dllexport)
#else
#define PROBE_EXPORT __attribute__((visibility("default")))
#endif

typedef struct probe_table probe_table;
typedef int (CEF_CALLBACK *probe_call)(probe_table* self, const int* value);

struct probe_table {
  probe_call call;
  int bias;
};

static int CEF_CALLBACK add_bias(probe_table* self, const int* value) {
  return self->bias + *value;
}

PROBE_EXPORT int probe_invoke(probe_table* table, int value) {
  return table->call(table, &value);
}

PROBE_EXPORT probe_table* probe_get_table(void) {
  static probe_table table = {add_bias, -30};
  return &table;
}

typedef struct fixture_reference {
  cef_base_ref_counted_t base;
  void* reserved[160];
  atomic_int references;
} fixture_reference;

static fixture_reference browser;
static fixture_reference frame;
static fixture_reference host;
static atomic_int frame_valid;
static atomic_int close_count;

static void CEF_CALLBACK fixture_add_ref(cef_base_ref_counted_t* self) {
  atomic_fetch_add(&((fixture_reference*)self)->references, 1);
}

static int CEF_CALLBACK fixture_release(cef_base_ref_counted_t* self) {
  return atomic_fetch_sub(&((fixture_reference*)self)->references, 1) == 1;
}

static int CEF_CALLBACK browser_valid(cef_browser_t* self) {
  return self == (cef_browser_t*)&browser;
}

static int CEF_CALLBACK browser_id(cef_browser_t* self) {
  return browser_valid(self) ? 73 : -1;
}

static int CEF_CALLBACK get_frame_valid(cef_frame_t* self) {
  return self == (cef_frame_t*)&frame && atomic_load(&frame_valid);
}

static cef_frame_t* CEF_CALLBACK get_frame(cef_browser_t* self) {
  if (!browser_valid(self)) return NULL;
  fixture_add_ref(&frame.base);
  return (cef_frame_t*)&frame;
}

static cef_browser_host_t* CEF_CALLBACK get_host(cef_browser_t* self) {
  if (!browser_valid(self)) return NULL;
  fixture_add_ref(&host.base);
  return (cef_browser_host_t*)&host;
}

static void CEF_CALLBACK close_browser(cef_browser_host_t* self, int force) {
  if (self == (cef_browser_host_t*)&host && force) atomic_fetch_add(&close_count, 1);
}

static void fixture_initialize(fixture_reference* object, size_t size) {
  memset(object, 0, sizeof(*object));
  object->base.size = size;
  object->base.add_ref = fixture_add_ref;
  object->base.release = fixture_release;
  atomic_init(&object->references, 1);
}

PROBE_EXPORT cef_browser_t* probe_create_browser(void) {
  _Static_assert(sizeof(cef_browser_t) <= offsetof(fixture_reference, references), "browser");
  _Static_assert(sizeof(cef_frame_t) <= offsetof(fixture_reference, references), "frame");
  _Static_assert(sizeof(cef_browser_host_t) <= offsetof(fixture_reference, references), "host");
  fixture_initialize(&browser, sizeof(cef_browser_t));
  fixture_initialize(&frame, sizeof(cef_frame_t));
  fixture_initialize(&host, sizeof(cef_browser_host_t));
  atomic_store(&frame_valid, 1);
  atomic_store(&close_count, 0);
  cef_browser_t* object = (cef_browser_t*)&browser;
  object->get_identifier = browser_id;
  object->is_valid = browser_valid;
  object->get_host = get_host;
  object->get_main_frame = get_frame;
  ((cef_frame_t*)&frame)->is_valid = get_frame_valid;
  ((cef_browser_host_t*)&host)->close_browser = close_browser;
  return object;
}

PROBE_EXPORT int probe_total_browser_refs(void) {
  return atomic_load(&browser.references) + atomic_load(&frame.references) + atomic_load(&host.references);
}

PROBE_EXPORT void probe_invalidate_frame(void) {
  atomic_store(&frame_valid, 0);
}

PROBE_EXPORT int probe_close_requests(void) {
  return atomic_load(&close_count);
}

PROBE_EXPORT void probe_before_close(cef_client_t* client) {
  cef_life_span_handler_t* handler = client->get_life_span_handler(client);
  fixture_add_ref(&browser.base);
  handler->on_before_close(handler, (cef_browser_t*)&browser);
  handler->base.release(&handler->base);
}

PROBE_EXPORT void probe_paint(cef_render_handler_t* handler, int invalid, unsigned char* buffer) {
  unsigned char pixels[] = {1, 2, 3, 4};
  if (buffer)
    memcpy(buffer, pixels, sizeof(pixels));
  else
    buffer = pixels;
  cef_rect_t rect = {0, 0, 1, 1};
  fixture_add_ref(&browser.base);
  handler->on_paint(handler, (cef_browser_t*)&browser, PET_VIEW, 1, &rect,
                    buffer, invalid ? -1 : 1, 1);
  memset(buffer, 0, sizeof(pixels));
}

PROBE_EXPORT int probe_ime_range(cef_render_handler_t* handler) {
  if (!handler->on_ime_composition_range_changed) return 0;
  cef_range_t range = {3, 5};
  cef_rect_t bounds[] = {{2, 3, 4, 5}, {6, 3, 8, 5}};
  fixture_add_ref(&browser.base);
  handler->on_ime_composition_range_changed(handler, (cef_browser_t*)&browser,
                                            &range, 2, bounds);
  memset(bounds, 0, sizeof(bounds));
  return 1;
}

PROBE_EXPORT void probe_keyboard(cef_render_handler_t* handler) {
  fixture_add_ref(&browser.base);
  handler->on_virtual_keyboard_requested(handler, (cef_browser_t*)&browser,
                                          CEF_TEXT_INPUT_MODE_EMAIL);
}

#if defined(OS_WIN)
PROBE_EXPORT void probe_texture(cef_render_handler_t* handler, void* handle) {
  cef_rect_t rect = {2, 3, 4, 5};
  cef_accelerated_paint_info_t info = {0};
  info.size = sizeof(info);
  info.shared_texture_handle = handle;
  info.format = CEF_COLOR_TYPE_BGRA_8888;
  fixture_add_ref(&browser.base);
  handler->on_accelerated_paint(handler, (cef_browser_t*)&browser, PET_POPUP,
                                1, &rect, &info);
}
#endif

PROBE_EXPORT int probe_run_task(cef_thread_id_t thread, cef_task_t* task) {
  if (thread != TID_RENDERER || task->base.size != sizeof(cef_task_t)) {
    task->base.release(&task->base);
    return 0;
  }
  task->execute(task);
  task->execute(task);
  task->base.release(&task->base);
  return 1;
}
