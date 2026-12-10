#define BUILDING_CEF_SHARED
#include "include/cef_api_hash.h"
#include "include/cef_version.h"

CEF_EXPORT const char* cef_api_hash(int version, int entry) {
  (void)version;
  return entry == 2 ? CEF_COMMIT_HASH : "wrong-hash-for-test";
}

CEF_EXPORT int cef_api_version(void) {
  return CEF_API_VERSION;
}
