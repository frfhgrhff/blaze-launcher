using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace Quartzcraft.Core;

/// <summary>跨平台文件 / 文件夹选择（走 Avalonia StorageProvider，Windows / macOS / Linux 同一套实现）。</summary>
public static class FilePicker
{
    public static async Task<string?> PickFileAsync(Window? owner, string title, string typeName, params string[] patterns)
    {
        if (owner is null) return null;
        try
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType(typeName) { Patterns = patterns } },
            });
            return files.Count > 0 ? files[0].TryGetLocalPath() : null;
        }
        catch { return null; }
    }

    public static async Task<IReadOnlyList<string>> PickFilesAsync(Window? owner, string title, string typeName, params string[] patterns)
    {
        if (owner is null) return [];
        try
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = true,
                FileTypeFilter = new[] { new FilePickerFileType(typeName) { Patterns = patterns } },
            });
            return files.Select(f => f.TryGetLocalPath()).Where(p => p is not null).Select(p => p!).ToList();
        }
        catch { return []; }
    }

    public static async Task<string?> SaveFileAsync(Window? owner, string title, string suggestedName, string typeName, string extension)
    {
        if (owner is null) return null;
        try
        {
            var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = suggestedName,
                DefaultExtension = extension.TrimStart('.'),
                ShowOverwritePrompt = true,
                FileTypeChoices = new[] { new FilePickerFileType(typeName) { Patterns = new[] { "*" + extension } } },
            });
            return file?.TryGetLocalPath();
        }
        catch { return null; }
    }

    public static async Task<string?> PickFolderAsync(Window? owner, string title)
    {
        if (owner is null) return null;
        try
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
            });
            return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        }
        catch { return null; }
    }
}
