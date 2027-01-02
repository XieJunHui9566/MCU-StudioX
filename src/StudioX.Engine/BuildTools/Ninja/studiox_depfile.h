// MCU StudioX. Apache-2.0. Ninja 1.10 consumes ANSI build files even when
// a compiler writes UTF-8 dependencies. Do not guess between existing paths.
static std::string StudioXDependency(const StringPiece& input) {
  size_t i = 0;
  while (i < input.len_ && static_cast<unsigned char>(input.str_[i]) < 128) ++i;
  if (i == input.len_ || input.len_ >= 32768 || GetACP() == CP_UTF8) return {};
  int n = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, input.str_,
                              int(input.len_), NULL, 0);
  if (n <= 0) return {};
  std::wstring wide(n, L'\0');
  if (MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, input.str_,
                          int(input.len_), &wide[0], n) != n) return {};
  BOOL replaced = FALSE;
  auto encode = [&](char* p, int capacity) {
    return WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS, wide.data(), n,
                               p, capacity, NULL, &replaced);
  };
  int size = encode(NULL, 0);
  if (size <= 0 || replaced) return {};
  std::string ansi(size, '\0');
  if (encode(&ansi[0], size) != size || replaced) return {};
  std::wstring check(n, L'\0');
  if (MultiByteToWideChar(CP_ACP, MB_ERR_INVALID_CHARS, ansi.data(),
                          size, &check[0], n) != n || check != wide) return {};
  if (GetFileAttributesA(input.AsString().c_str()) != INVALID_FILE_ATTRIBUTES)
    return {};
  DWORD e = GetLastError();
  if (e != ERROR_FILE_NOT_FOUND && e != ERROR_PATH_NOT_FOUND &&
      e != ERROR_INVALID_NAME && e != ERROR_NO_UNICODE_TRANSLATION) return {};
  DWORD attr = GetFileAttributesW(wide.c_str());
  if (attr == INVALID_FILE_ATTRIBUTES ||
      (attr & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) return {};
  return ansi;
}
