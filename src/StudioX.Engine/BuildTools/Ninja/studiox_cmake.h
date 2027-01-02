// MCU StudioX. Apache-2.0. CMake's simple Windows command chains in AppContainer.
// Only explicit executable paths and directory changes are recognized.
// Leave actual shell scripts and expansions to the original cmd.exe.
#include <string>
#include <vector>
namespace {
using std::wstring;
struct CMakeStep {
  wstring path;
  wstring command;  // Empty for cd.
};

wstring TrimStep(const wstring& s) {
  size_t first = s.find_first_not_of(L" \t");
  if (first == wstring::npos) return {};
  return s.substr(first, s.find_last_not_of(L" \t") - first + 1);
}

bool ParseCMakeStep(const wstring& step, CMakeStep* result) {
  if (_wcsicmp(step.c_str(), L"cd .") == 0) {
    result->path = L".";
    return true;
  }
  bool cd = !_wcsnicmp(step.c_str(), L"cd /D ", 6);
  auto path = cd ? TrimStep(step.substr(6)) : step;
  if (path.empty()) return false;
  if (path[0] == L'"') {
    size_t quote = path.find(L'"', 1);
    if (quote == wstring::npos || (quote + 1 < path.size() &&
        (cd || (path[quote + 1] != L' ' && path[quote + 1] != L'\t')))) return false;
    path = path.substr(1, quote - 1);
  } else if (!cd) {
    path = path.substr(0, path.find_first_of(L" \t"));
  }
  if (path.empty() || path.find(L'"') != wstring::npos ||
      path.find_first_of(L"\\/") == wstring::npos) return false;
  if (!cd) {
    if (path.size() < 5 || _wcsicmp(path.c_str() + path.size() - 4, L".exe")) return false;
    result->command = step;
  }
  result->path = path;
  return true;
}

bool IsSystemShell(wstring shell) {
  wchar_t system[MAX_PATH + 1] = {};
  if (!GetSystemDirectoryW(system, MAX_PATH)) return false;
  if (shell.size() > 2 && shell.front() == L'"' && shell.back() == L'"')
    shell = shell.substr(1, shell.size()-2);
  std::replace(shell.begin(), shell.end(), L'/', L'\\');
  return !_wcsicmp(shell.c_str(), (wstring(system) + L"\\cmd.exe").c_str()) ||
         !_wcsicmp(shell.c_str(), L"cmd.exe");
}

bool ParseCMakeChain(const wstring& text, std::vector<CMakeStep>* steps, int depth = 0) {
  if (depth >= 8) return false;
  bool quoted = false;
  size_t begin = 0;
  for (size_t i = 0; i <= text.size(); ++i) {
    if (i != text.size()) {
      wchar_t c = text[i];
      if (c == L'%' || c == L'\n' || c == L'\r') return false;
      if (c == L'"') quoted = !quoted;
      if (quoted) continue;
      if (wcschr(L"^|<>()!", c)) return false;
      if (c != L'&') continue;
      if (i + 1 >= text.size() || text[i+1] != L'&') return false;
    }
    wstring item = TrimStep(text.substr(begin, i-begin));
    // CMake wraps POST_BUILD in a second cmd /C. Flatten only the final
    // wrapper: the child cwd cannot affect a subsequent command in this case.
    size_t cut = item.find(L" /C \"");
    if (cut != wstring::npos && IsSystemShell(TrimStep(item.substr(0, cut)))) {
      if (i != text.size() || item.back() != L'"') return false;
      std::vector<CMakeStep> nested;
      if (!ParseCMakeChain(item.substr(cut+5, item.size()-cut-6), &nested, depth+1))
        return false;
      steps->insert(steps->end(), nested.begin(), nested.end());
    } else {
      CMakeStep step;
      if (!ParseCMakeStep(item, &step)) return false;
      steps->push_back(step);
    }
    begin = i + 2;
    ++i;
  }
  return !quoted && steps->size() > 1 && steps->front().command.empty();
}

const wchar_t marker[] = L" --studiox-cmake-command ";
bool StartStudioXCommand(const std::string& command, DWORD flags, STARTUPINFOA* info,
                         PROCESS_INFORMATION* child) {
  const char* cmd = command.c_str();
  const char* start = strstr(cmd, " /C \"");
  if (start && command.back() == '"') {
    int count = MultiByteToWideChar(CP_ACP, MB_ERR_INVALID_CHARS, cmd, -1, nullptr, 0);
    wstring full(count, L'\0');
    if (count && MultiByteToWideChar(CP_ACP, MB_ERR_INVALID_CHARS, cmd, -1, &full[0], count)) {
      full.pop_back();
      size_t cut = full.find(L" /C \"");
      if (IsSystemShell(TrimStep(full.substr(0, cut)))) {
        wstring body = full.substr(cut + 5, full.size() - cut - 6);
        std::vector<CMakeStep> steps;
        if (ParseCMakeChain(body, &steps)) {
          wchar_t self[32768];
          DWORD n = GetModuleFileNameW(NULL, self, 32768);
          if (!n || n >= 32768) return false;
          wstring args = L"\"" + wstring(self) + L"\"" + marker + body;
          STARTUPINFOW wide = {};
          wide.cb = sizeof(wide);
          wide.dwFlags = info->dwFlags;
          wide.hStdInput = info->hStdInput;
          wide.hStdOutput = info->hStdOutput;
          wide.hStdError = info->hStdError;
          return CreateProcessW(self, &args[0], NULL, NULL, TRUE, flags, NULL, NULL, &wide, child);
        }
      }
    }
  }
  return CreateProcessA(NULL, const_cast<char*>(cmd), NULL, NULL, TRUE, flags, NULL, NULL, info, child);
}
} // namespace

int RunStudioXCommand() {
  const wchar_t* first = wcsstr(GetCommandLineW(), marker);
  std::vector<CMakeStep> steps;
  if (!first || !ParseCMakeChain(first + wcslen(marker), &steps)) return 1;
  for (auto& step : steps) {
    if (step.command.empty()) {
      if (!SetCurrentDirectoryW(step.path.c_str())) Win32Fatal("SetCurrentDirectory");
      continue;
    }
    wchar_t path[32768];
    DWORD n = GetFullPathNameW(step.path.c_str(), 32768, path, NULL);
    if (!n || n >= 32768) Win32Fatal("GetFullPathName");
    STARTUPINFOW info = {};
    info.cb = sizeof(info);
    info.dwFlags = STARTF_USESTDHANDLES;
    info.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    info.hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE);
    info.hStdError = GetStdHandle(STD_ERROR_HANDLE);
    PROCESS_INFORMATION child = {};
    if (!CreateProcessW(path, &step.command[0], NULL, NULL, TRUE, 0, NULL, NULL, &info, &child))
      Win32Fatal("CreateProcess");
    CloseHandle(child.hThread);
    DWORD exit_code;
    if (WaitForSingleObject(child.hProcess, INFINITE) != WAIT_OBJECT_0 ||
        !GetExitCodeProcess(child.hProcess, &exit_code)) Win32Fatal("WaitForSingleObject");
    CloseHandle(child.hProcess);
    if (exit_code) return static_cast<int>(exit_code);
  }
  return 0;
}
