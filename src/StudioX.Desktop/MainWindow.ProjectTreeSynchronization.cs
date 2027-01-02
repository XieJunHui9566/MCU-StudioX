namespace StudioX.Desktop;

using System.Windows.Controls;
using StudioX.Application;
using StudioX.Application.Editing;

public partial class MainWindow
{
    private async Task RefreshBuildArtifactsTreeAsync(string directory)
    {
        var session = projectChangeSession;
        bool Current() => !closing && !closed && string.Equals(projectDirectory, directory, StringComparison.OrdinalIgnoreCase) &&
            ReferenceEquals(projectChangeSession, session);
        if (!Current())
        {
            return;
        }
        // 用户取消编译后仍刷新产物；关闭或切换工程则终止刷新，避免更新另一个工程。
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            projectSyncCancellation?.Token ?? CancellationToken.None, projectTreeCancellation?.Token ?? CancellationToken.None);
        try
        {
            await projectSyncGate.WaitAsync(lifetime.Token);
            try
            {
                if (Current())
                {
                    // 只核对已加载的目录，不重新建立整棵树，也不触发源码同步和构建结果失效。
                    await SynchronizeProjectTreeAsync(new(directory, 0, [], RequiresRescan: true), lifetime.Token);
                }
            }
            finally
            {
                projectSyncGate.Release();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Log("构建产物目录刷新失败，可按 F5 重试；原始构建结果保留：" + error);
        }
    }

    // 宽目录仍立即建立全部文件节点，保持选择、排序和右键操作的语义。
    // 只有进入虚拟化视口、实际套用模板的文件才需要图标和文字控件。
    private sealed class ProjectFileNode : TreeViewItem
    {
        public override void OnApplyTemplate()
        {
            if (Header is string name && Tag is ProjectEntry entry)
            {
                Header = FileLabel(name, false);
                if (!entry.IsLink)
                {
                    ToolTip = entry.RelativePath;
                }
            }
            base.OnApplyTemplate();
        }
    }

    private TreeViewItem CreateProjectNode(ProjectEntry item)
    {
        var deviceSupport = item.IsDirectory && item.RelativePath == "device";
        var node = item.IsDirectory
            ? new TreeViewItem { Header = FileLabel(item.Name, true, deviceSupport ? " · 器件支持" : "") }
            : new ProjectFileNode { Header = item.Name, Style = (System.Windows.Style)ProjectTree.FindResource(typeof(TreeViewItem)) };
        node.Tag = item;
        if (item.IsLink)
        {
            node.IsEnabled = false;
            node.ToolTip = item.RelativePath + "（链接目录或文件暂不展开）";
        }
        if (item.IsDirectory && !item.IsLink)
        {
            node.ToolTip = deviceSupport ? "厂商 SDK、寄存器定义、启动文件及内部构建配置；应用代码在 src 中维护。" : item.RelativePath;
            node.Items.Add(new TreeViewItem { Header = "正在读取…", IsEnabled = false });
            node.Expanded += Directory_Expanded;
            node.Collapsed += (_, args) =>
            {
                if (args.OriginalSource == node)
                {
                    SetFolderIcon(node, false);
                }
            };
        }
        return node;
    }

    // 一次生成可能涉及几千个输入，目录与编辑器只需按自身深度查找，不逐个遍历整批通知。
    private sealed class AffectedProjectPaths
    {
        private readonly HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> parents = new(StringComparer.OrdinalIgnoreCase);
        private readonly bool all;

        public AffectedProjectPaths(ProjectChangeBatch batch)
        {
            all = batch.RequiresRescan;
            if (all)
            {
                return;
            }
            foreach (var change in batch.Changes)
            {
                paths.Add(change.Path);
                if (change.Kind != ProjectFileChangeKind.Changed)

                {
                    parents.Add(ProjectFileService.ParentDirectory(change.Path));
                }
                if (change.PreviousPath is { } previous)
                {
                    paths.Add(previous);
                    parents.Add(ProjectFileService.ParentDirectory(previous));
                }
            }
        }

        public bool Includes(string path)
        {
            if (all)
            {
                return true;
            }
            for (var current = path; current.Length > 0; current = ProjectFileService.ParentDirectory(current))

            {
                if (paths.Contains(current))
                {
                    return true;
                }
            }
            return false;
        }

        public bool RefreshDirectory(string path) => parents.Contains(path) || Includes(path);
    }

    private async Task SynchronizeProjectTreeAsync(ProjectChangeBatch batch, CancellationToken token, AffectedProjectPaths? affected = null)
    {
        affected ??= new AffectedProjectPaths(batch);
        var selected = SelectedProjectEntry?.RelativePath;
        await Task.WhenAll(loadingProjectDirectories.Values.ToArray()).WaitAsync(token);
        var renames = batch.Changes.Where(change => change.Kind == ProjectFileChangeKind.Renamed).ToArray();
        var movedNodes = new Dictionary<string, TreeViewItem>(StringComparer.OrdinalIgnoreCase);
        void Gather(ItemsControl parent)
        {
            foreach (var node in parent.Items.OfType<TreeViewItem>())
            {
                if (node.Tag is not ProjectEntry entry)
                {
                    continue;
                }
                foreach (var rename in renames)
                {
                    if (ProjectFileService.ContainsPath(rename.PreviousPath!, entry.RelativePath))
                    {
                        var path = rename.Path + entry.RelativePath[rename.PreviousPath!.Length..];
                        entry = entry with
                        {
                            RelativePath = path,
                            Name = Path.GetFileName(path)
                        };
                        node.Tag = entry;
                        movedNodes[path] = node;
                        if (path == rename.Path)
                        {
                            node.Header = FileLabel(entry.Name, entry.IsDirectory);
                            SetFolderIcon(node, node.IsExpanded);
                        }
                        node.ToolTip = path;
                    }
                }
                if (entry.IsDirectory && loadedProjectDirectories.Contains(node))
                {
                    Gather(node);
                }
            }
        }
        if (renames.Length > 0)
        {
            Gather(ProjectTree);
        }
        foreach (var rename in renames)
        {
            if (selected is not null && ProjectFileService.ContainsPath(rename.PreviousPath!, selected))
            {
                selected = rename.Path + selected[rename.PreviousPath!.Length..];
            }
        }
        // 已加载的子树移入尚未展开的目录时，也沿新父路径挂回原节点，保留展开与选择。
        foreach (var rename in renames)
        {
            if (movedNodes.TryGetValue(rename.Path, out var moved) &&
                (loadedProjectDirectories.Contains(moved) || moved.IsSelected || selected is not null && ProjectFileService.ContainsPath(rename.Path, selected)) &&
                await FindProjectNodeAsync(ProjectFileService.ParentDirectory(rename.Path), token) is
                { Tag: ProjectEntry { IsDirectory: true, IsLink: false } } target)
            {
                await LoadChildrenAsync(target, token);
                target.IsExpanded = moved.IsExpanded || selected is not null && ProjectFileService.ContainsPath(rename.Path, selected) || target.IsExpanded;
            }
        }
        // 直接使用已加载目录集合，按父目录在前的顺序核对；没有改名时无需遍历整棵树的文件节点。
        var directories = loadedProjectDirectories.OrderBy(node => ((ProjectEntry)node.Tag).RelativePath.Length).ToArray();
        var movedItems = movedNodes.Values.ToHashSet();
        foreach (var node in directories)
        {
            token.ThrowIfCancellationRequested();
            if (!loadedProjectDirectories.Contains(node))
            {
                continue;
            }
            var path = ((ProjectEntry)node.Tag).RelativePath;
            if (!affected.RefreshDirectory(path))
            {
                continue;
            }
            IReadOnlyList<ProjectEntry> entries;
            try
            {
                entries = await services.Files.ListAsync(batch.Directory, path, token);
            }
            catch (DirectoryNotFoundException)
            {
                loadedProjectDirectories.Remove(node);
                continue;
            }
            token.ThrowIfCancellationRequested();
            if (renames.Length == 0 && entries.Count == node.Items.Count && MatchesDirectory(entries, node))
            {
                continue;
            }
            var existing = new Dictionary<string, TreeViewItem>(node.Items.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var child in node.Items.OfType<TreeViewItem>())
            {
                if (child.Tag is ProjectEntry item)
                {
                    existing.TryAdd(item.RelativePath, child);
                }
            }
            // 新节点在下方分批创建，避免一次导入大量文件时阻塞输入。
            var desired = entries.Select(entry => (movedNodes.TryGetValue(entry.RelativePath, out var child) || existing.TryGetValue(entry.RelativePath, out child)) && child.Tag is ProjectEntry before &&
                before.IsDirectory == entry.IsDirectory && before.IsLink == entry.IsLink ? child : null).ToArray();
            var retained = desired.OfType<TreeViewItem>().ToHashSet();
            for (var i = node.Items.Count - 1; i >= 0; i--)
            {
                if (node.Items[i] is not TreeViewItem obsolete || retained.Contains(obsolete))
                {
                    continue;
                }
                if (!movedItems.Contains(obsolete))
                {
                    RemoveProjectTreeCache(obsolete);
                }
                node.Items.RemoveAt(i);
            }
            for (var i = 0; i < desired.Length; i++)
            {
                var child = desired[i] ?? CreateProjectNode(entries[i]);
                if (child.Tag is not ProjectEntry before || before != entries[i])
                {
                    child.Tag = entries[i];
                    child.Header = FileLabel(entries[i].Name, entries[i].IsDirectory);
                    SetFolderIcon(child, child.IsExpanded);
                    child.ToolTip = entries[i].RelativePath;
                }
                // 若首项改名排到末尾，只摘下该项。用位置比较替代逐项 IndexOf，避免挪动其余几千个节点。
                while (i < node.Items.Count && node.Items[i] is TreeViewItem displaced &&
                    !ReferenceEquals(displaced, child) && movedItems.Contains(displaced))
                {
                    node.Items.RemoveAt(i);
                }
                if (i >= node.Items.Count || !ReferenceEquals(node.Items[i], child))
                {
                    if (ItemsControl.ItemsControlFromItemContainer(child) is { } owner)
                    {
                        owner.Items.Remove(child);
                    }
                    node.Items.Insert(i, child);
                }
                if (entries[i].RelativePath.Equals(selected, StringComparison.OrdinalIgnoreCase))
                {
                    child.IsSelected = true;
                }
                if (i % 128 == 127)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                    }, System.Windows.Threading.DispatcherPriority.Background, token);
                }
            }
        }
        foreach (var orphan in movedNodes.Values.Where(node => ItemsControl.ItemsControlFromItemContainer(node) is null))
        {
            RemoveProjectTreeCache(orphan);
        }
    }

    private static bool MatchesDirectory(IReadOnlyList<ProjectEntry> entries, TreeViewItem node)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (node.Items[i] is not TreeViewItem { Tag: ProjectEntry item } || item != entries[i])
            {
                return false;
            }
        }
        return true;
    }

    private void RemoveProjectTreeCache(TreeViewItem node)
    {
        loadedProjectDirectories.Remove(node);
        foreach (var child in node.Items.OfType<TreeViewItem>())
        {
            RemoveProjectTreeCache(child);
        }
    }
}
