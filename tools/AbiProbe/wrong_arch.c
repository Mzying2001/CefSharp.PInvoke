#if defined(_WIN32)
__declspec(dllexport)
#else
__attribute__((visibility("default")))
#endif
int probe_wrong_architecture(void) {
  return -1;
}
