#include "include/internal/cef_export.h"

#if defined(OS_WIN)
#define PROBE_EXPORT __declspec(dllexport)
#else
#define PROBE_EXPORT __attribute__((visibility("default")))
#endif

PROBE_EXPORT const char* cef_api_hash(int version, int entry) {
  (void)version;
  (void)entry;
  return "wrong-hash-for-test";
}

PROBE_EXPORT int cef_api_version(void) {
  return 987654;
}
