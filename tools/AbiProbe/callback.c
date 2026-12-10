#include "include/internal/cef_export.h"

#include <stdint.h>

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
