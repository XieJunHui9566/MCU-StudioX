namespace StudioX.Desktop;

using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using StudioX.Application;
using StudioX.Engine;
using StudioX.Foundation;

public partial class MainWindow
{
    private enum ExplorerCreation
    {
        File, Markdown, Folder
    }

    private ContextMenu? explorerMenu;
    private ProjectEntry? explorerMenuEntry;
    private bool explorerMouseContext;
    private ProjectEntry? SelectedProjectEntry => (ProjectTree.SelectedItem as TreeViewItem)?.Tag as ProjectEntry;
    private ProjectEntry? RootProjectEntry => (ProjectTree.Items.Cast<object>().FirstOrDefault() as TreeViewItem)?.Tag as ProjectEntry;
    private static string DestinationFolder(ProjectEntry entry) => entry.IsDirectory ? entry.RelativePath : ProjectFileService.ParentDirectory(entry.RelativePath);

    private void InitializeExplorer()
    {
        var menu = new ContextMenu();
        SetMenuColors(menu);
        explorerMenu = menu;
        MenuItem Add(string label, string gesture, Func<ProjectEntry, CancellationToken, Task> action)
        {
            var item = new MenuItem { Header = label, InputGestureText = gesture };
            item.Click += async (_, _) =>
            {
                if (explorerMenuEntry is { } entry)
                {
                    await RunAsync(token => action(entry, token));
                }
            };
            menu.Items.Add(item);
            return item;
        }
        var open = Add("打开", "Enter", OpenExplorerEntryAsync);
        var importAg32 = Add("导入 AG32 外设配置…", "", async (entry, token) =>
        {
            var root = RequireProject();
            var path = services.Files.GetEntryPath(root, entry.RelativePath);
            await ImportAg32ConfigurationAsync(root, await Ag32ConfigurationFile.ReadAsync(path, token), token);
        });
        menu.Items.Add(new Separator());
        var file = Add("新建文件…", "", (entry, token) => CreateExplorerEntryAsync(entry, ExplorerCreation.File, token));
        var markdown = Add("新建 Markdown 文档…", "", (entry, token) => CreateExplorerEntryAsync(entry, ExplorerCreation.Markdown, token));
        var folder = Add("新建文件夹…", "", (entry, token) => CreateExplorerEntryAsync(entry, ExplorerCreation.Folder, token));
        menu.Items.Add(new Separator());
        var copy = Add("复制", "Ctrl+C", (entry, _) =>
        {
            CopyExplorerEntry(entry);
            return Task.CompletedTask;
        });
        var paste = Add("粘贴", "Ctrl+V", PasteExplorerEntriesAsync);
        var rename = Add("重命名…", "F2", RenameExplorerEntryAsync);
        menu.Items.Add(new Separator());
        Add("复制完整路径", "", (entry, _) =>
        {
            Clipboard.SetText(services.Files.GetEntryPath(RequireProject(), entry.RelativePath));
            return Task.CompletedTask;
        });
        Add("复制相对路径", "", (entry, _) =>
        {
            Clipboard.SetText(entry.RelativePath.Length == 0 ? "." : entry.RelativePath);
            return Task.CompletedTask;
        });
        Add("在资源管理器中显示", "", (entry, _) =>
        {
            services.Files.ShowInExplorer(RequireProject(), entry.RelativePath);
            return Task.CompletedTask;
        });
        menu.Items.Add(new Separator());
        Add("刷新", "F5", async (entry, token) =>
        {
            await ResynchronizeProjectFilesAsync(token);
        });
        menu.Opened += (_, _) =>
        {
            if (!explorerMouseContext)
            {
                explorerMenuEntry = SelectedProjectEntry ?? RootProjectEntry;
            }
            var entry = explorerMenuEntry;
            importAg32.Visibility = entry is { IsDirectory: false } && Ag32ConfigurationFile.IsConfigurationFile(entry.RelativePath) &&
                currentProjectManifest is { } project && Ag32DeviceCatalog.Find(project.DeviceId)?.CanMap == true
                ? Visibility.Visible : Visibility.Collapsed;
            var available = entry is { IsLink: false } && projectDirectory is not null && pendingOperation.IsCompleted && !closing;
            foreach (var item in menu.Items.OfType<MenuItem>())
            {
                item.IsEnabled = available;
            }
            if (!available || entry is null)
            {
                return;
            }
            var target = DestinationFolder(entry);
            file.IsEnabled = markdown.IsEnabled = folder.IsEnabled = !services.Debugger.IsActive && ProjectFileService.CanCreateIn(target);
            rename.IsEnabled = !services.Debugger.IsActive && ProjectFileService.CanRenameEntry(entry.RelativePath);
            copy.IsEnabled = entry.RelativePath.Length > 0;
            try
            {
                paste.IsEnabled = !services.Debugger.IsActive && ProjectFileService.CanCreateIn(target) && Clipboard.ContainsFileDropList();
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                paste.IsEnabled = false;
            }
            open.Header = entry.IsDirectory ? "展开 / 折叠" : "打开";
        };
        menu.Closed += (_, _) => explorerMouseContext = false;
        ProjectTree.ContextMenu = menu;
        ProjectTree.PreviewKeyDown += Explorer_PreviewKeyDown;
        ProjectTree.PreviewMouseRightButtonDown += (_, e) =>
        {
            var node = FindTreeNode(e.OriginalSource as DependencyObject);
            if (node?.Tag is ProjectEntry entry)
            {
                node.IsSelected = true;
                node.Focus();
                explorerMenuEntry = entry;
            }
            else
            {
                explorerMenuEntry = RootProjectEntry;
                ProjectTree.Focus();
            }
            explorerMouseContext = true;
        };
    }
    private async void Explorer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var entry = SelectedProjectEntry ?? RootProjectEntry;
        if (entry is null || entry.IsLink)
        {
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.C && entry.RelativePath.Length > 0)
        {
            e.Handled = true;
            await RunAsync(_ =>
            {
                CopyExplorerEntry(entry);
                return Task.CompletedTask;
            });
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.V && ProjectFileService.CanCreateIn(DestinationFolder(entry)))
        {
            e.Handled = true;
            await RunAsync(token => PasteExplorerEntriesAsync(entry, token));
        }
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.F2)
        {
            e.Handled = true;
            await RunAsync(token => RenameExplorerEntryAsync(entry, token));
        }
    }
    private static TreeViewItem? FindTreeNode(DependencyObject? element)
    {
        while (element is not null && element is not TreeViewItem)
        {
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return element as TreeViewItem;
    }
    private async Task OpenExplorerEntryAsync(ProjectEntry entry, CancellationToken token)
    {
        if (!entry.IsDirectory)
        {
            await OpenSourceAsync(entry.RelativePath, token);
            return;
        }
        if (await FindProjectNodeAsync(entry.RelativePath, token) is { } node)
        {
            node.IsExpanded = !node.IsExpanded;
            if (node.IsExpanded)
            {
                await LoadChildrenAsync(node, token);
            }
        }
    }
    private void CopyExplorerEntry(ProjectEntry entry)
    {
        var paths = new StringCollection { services.Files.GetEntryPath(RequireProject(), entry.RelativePath) };
        Clipboard.SetFileDropList(paths);
        Status.Text = "已复制磁盘文件：" + entry.Name;
    }
    private static string MarkdownEntryName(string name) => CodeLanguage.IsMarkdown(name) ? name : name + ".md";

    private async Task CreateExplorerEntryAsync(ProjectEntry entry, ExplorerCreation kind, CancellationToken token)
    {
        EnsureNoActiveDebug();
        var parent = DestinationFolder(entry);
        var logicFolder = currentProjectManifest?.Logic is not null && (parent.Equals("logic", StringComparison.OrdinalIgnoreCase) || parent.StartsWith("logic/", StringComparison.OrdinalIgnoreCase));
        var (title, suggestedName) = kind switch
        {
            ExplorerCreation.Folder => ("新建文件夹", "新建文件夹"),
            ExplorerCreation.Markdown => ("新建 Markdown 文档", "新文档.md"),
            _ => ("新建文件", logicFolder ? "user_module.v" : "untitled.c")
        };
        var directory = kind == ExplorerCreation.Folder;
        var dialog = new EntryNameWindow(title, "位置：" + (parent.Length == 0 ? "工程根目录" : parent), suggestedName, directory) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }
        var name = kind == ExplorerCreation.Markdown ? MarkdownEntryName(dialog.EntryName) : dialog.EntryName;
        await CreateExplorerEntryCoreAsync(parent, name, directory, token);
    }
    private async Task CreateExplorerEntryCoreAsync(string parent, string name, bool directory, CancellationToken token)
    {
        var path = await services.Files.CreateEntryAsync(RequireProject(), parent, name, directory, token);
        await SynchronizeProjectFilesAsync(new(RequireProject(), 0,
            [new(path, StudioX.Application.Editing.ProjectFileChangeKind.Created)]), token);
        if (await FindProjectNodeAsync(path, token) is { } createdNode)
        {
            createdNode.IsSelected = true;
        }
        if (!directory)
        {
            await OpenSourceAsync(path, token);
        }
        var sourceFile = Path.GetExtension(path).ToLowerInvariant() is ".c" or ".cpp" or ".cc" or ".cxx" or ".s" or ".asm";
        var logicFile = !directory && currentProjectManifest?.Logic is not null && Path.GetExtension(path).ToLowerInvariant() is ".v" or ".sv" or ".ve";
        Status.Text = "已新建 " + path + (sourceFile ? graphicalRoot != null
            ? " · 请核对厂商源码列表或工程的用户源码登记设置" : " · 工程与构建 → 源码登记与编译列表可预览加入编译" : logicFile ? " · 逻辑文件需加入厂商逻辑工程" : "");
    }
    private async Task PasteExplorerEntriesAsync(ProjectEntry entry, CancellationToken token)
    {
        EnsureNoActiveDebug();
        if (!Clipboard.ContainsFileDropList())
        {
            return;
        }
        var sources = Clipboard.GetFileDropList().Cast<string>().ToArray();
        var paths = await services.Files.CopyEntriesAsync(RequireProject(), DestinationFolder(entry), sources, token);
        await SynchronizeProjectFilesAsync(new(RequireProject(), 0,
            paths.Select(path => new StudioX.Application.Editing.ProjectFileChange(path, StudioX.Application.Editing.ProjectFileChangeKind.Created)).ToArray()), token);
        if (paths.LastOrDefault() is { } last && await FindProjectNodeAsync(last, token) is { } pastedNode)
        {
            pastedNode.IsSelected = true;
        }
        Status.Text = $"已粘贴 {paths.Count} 项 · 同名文件保留为副本" +
            (paths.All(CodeLanguage.IsMarkdown) ? "" : "；可在源码登记与编译列表核对 C/C++ 源码" +
                (currentProjectManifest?.Logic is not null ? "，逻辑源文件需加入厂商逻辑工程" : ""));
    }
    private async Task RenameExplorerEntryAsync(ProjectEntry entry, CancellationToken token)
    {
        EnsureNoActiveDebug();
        if (!ProjectFileService.CanRenameEntry(entry.RelativePath))
        {
            return;
        }
        var dialog = new EntryNameWindow("重命名", "名称：" + entry.RelativePath, entry.Name, entry.IsDirectory) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.EntryName == entry.Name)
        {
            return;
        }
        await RenameExplorerEntryCoreAsync(entry, dialog.EntryName, token);
    }
    private async Task RenameExplorerEntryCoreAsync(ProjectEntry entry, string name, CancellationToken token)
    {
        EnsureNoActiveDebug();
        token.ThrowIfCancellationRequested();
        CloseCodeAssistance();
        CaptureEditorView();
        var previous = entry.RelativePath;
        ProjectFileService.ValidateEntryName(name);
        var parent = ProjectFileService.ParentDirectory(previous);
        var proposed = parent.Length == 0 ? name : parent + "/" + name;
        var mappedPaths = editorDocuments.Select(session => ProjectFileService.ContainsPath(previous, session.Source.RelativePath) ? proposed + session.Source.RelativePath[previous.Length..] : session.Source.RelativePath);
        if (mappedPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != editorDocuments.Count)
        {
            throw new StudioXException("EDITOR_PATH_OPEN", "目标路径已有打开的标签，请先处理该标签中的内容。");
        }
        var renamed = services.Files.RenameEntry(RequireProject(), previous, name);
        await SynchronizeProjectFilesAsync(new(RequireProject(), 0,
            [new(renamed, StudioX.Application.Editing.ProjectFileChangeKind.Renamed, previous)]), token);
        if (await FindProjectNodeAsync(renamed, token) is { } node)
        {
            node.IsSelected = true;
        }
        Status.Text = "已重命名为 " + renamed +
            (!entry.IsDirectory && CodeLanguage.IsMarkdown(previous) && CodeLanguage.IsMarkdown(renamed)
                ? "" : " · 可在源码登记与编译列表预览更新路径；#include 需另行核对");
    }
    private void RefreshActiveEditorMetadata()
    {
        if (activeDocument is not { } document)
        {
            return;
        }
        EditorBreadcrumb.Text = document.RelativePath.Replace("/", "  ›  ");
        EditorBreadcrumb.ToolTip = document.RelativePath;
        var language = CodeLanguage.ForFile(document.RelativePath);
        var encoding = document.Encoding.WebName.ToUpperInvariant();
        // 取第一个实际换行，避免每次切换或重命名文件时为状态栏复制整个缓冲区。
        var first = SourceEditor.Document.GetLineByNumber(1);
        var ending = first.DelimiterLength == 2 ? "CRLF" :
            first.DelimiterLength == 1 && SourceEditor.Document.GetCharAt(first.EndOffset) == '\r' ? "CR" : "LF";
        EditorLanguage.Text = $"{language}    ·    {encoding}    ·    {ending}" +
            (document.IsReadOnly ? "    ·    " + (document.ReadOnlyReason ?? "只读") : "");
        StatusLanguage.Text = IsMicroPythonProject && language == "Python" ? "MicroPython" : language;
        StatusEncoding.Text = encoding;
        ApplyDocumentLanguage();
        BindMarkdown();
    }
    private async Task RefreshExplorerLanguageAsync(CancellationToken token)
    {
        CloseCodeAssistance();
        try
        {
            await services.Intelligence.StartAsync(RequireProject(), token);
            QueueLiveDiagnostics();
            QueueOutlineRefresh(clear: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await RecordAnalysisFailureAsync("文件操作已完成，语言服务刷新失败；重新打开工程可重试", ex);
        }
    }
    private async Task<TreeViewItem?> FindProjectNodeAsync(string path, CancellationToken token = default)
    {
        if (ProjectTree.Items.Cast<object>().FirstOrDefault() is not TreeViewItem root)
        {
            return null;
        }
        if (path.Length == 0)
        {
            return root;
        }
        var node = root;
        var accumulated = "";
        foreach (var part in path.Split('/'))
        {
            if (node.Tag is not ProjectEntry { IsDirectory: true, IsLink: false })
            {
                return null;
            }
            node.IsExpanded = true;
            await LoadChildrenAsync(node, token);
            accumulated = accumulated.Length == 0 ? part : accumulated + "/" + part;
            var child = node.Items.OfType<TreeViewItem>().FirstOrDefault(item => item.Tag is ProjectEntry entry && entry.RelativePath.Equals(accumulated, StringComparison.OrdinalIgnoreCase));
            if (child is null)
            {
                return null;
            }
            node = child;
        }
        return node;
    }
    private async Task RefreshProjectTreeAsync(string? selected = null, string? renamedFrom = null, CancellationToken token = default)
    {
        selected ??= SelectedProjectEntry?.RelativePath ?? "";
        var expanded = new List<string>();
        void Capture(ItemsControl parent)
        {
            foreach (var child in parent.Items.OfType<TreeViewItem>())
            {
                // WPF 双击普通文件也可能改变 IsExpanded，刷新时只保存目录展开状态。
                if (child is { IsExpanded: true, Tag: ProjectEntry { IsDirectory: true, IsLink: false } entry })
                {
                    expanded.Add(entry.RelativePath);
                    Capture(child);
                }
                else if (child.IsExpanded)
                {
                    // 原地复用叶节点时也要清掉双击留下的展开标记。
                    child.IsExpanded = false;
                }
            }
        }
        Capture(ProjectTree);
        // 逻辑生成、模块导入等操作通常只改几个文件。复用外部同步的目录核对，保留未变化的节点。
        if (projectTreeCancellation is { IsCancellationRequested: false } &&
            ProjectTree.Items.Count == 1 && ProjectTree.Items[0] is TreeViewItem root && loadedProjectDirectories.Contains(root))
        {
            await projectSyncGate.WaitAsync(token);
            try
            {
                await SynchronizeProjectTreeAsync(new(RequireProject(), 0, [], RequiresRescan: true), token);
            }
            finally
            {
                projectSyncGate.Release();
            }
        }
        else
        {
            await PopulateProjectTreeAsync(WindowProjectTitle.Text, expandSource: false, token: token);
        }
        foreach (var path in expanded.OrderBy(path => path.Length))
        {
            var adjusted = renamedFrom is not null && ProjectFileService.ContainsPath(renamedFrom, path) ? selected + path[renamedFrom.Length..] : path;
            if (await FindProjectNodeAsync(adjusted, token) is { Tag: ProjectEntry { IsDirectory: true, IsLink: false } } node)
            {
                node.IsExpanded = true;
                await LoadChildrenAsync(node, token);
            }
        }
        if (await FindProjectNodeAsync(selected, token) is { } target)
        {
            target.IsSelected = true;
            target.BringIntoView();
        }
    }
}
