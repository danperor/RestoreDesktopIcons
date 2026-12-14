using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 随手备忘守护配置与待办列表原子持久化服务
/// </summary>
public static class TodoMemoStorageService
{
    private static readonly string StorageFilePath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "todo_memos.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    public static TodoMemoStoreModel Load()
    {
        if (!File.Exists(StorageFilePath))
            return new TodoMemoStoreModel();

        try
        {
            string json = File.ReadAllText(StorageFilePath);
            var store = JsonSerializer.Deserialize<TodoMemoStoreModel>(json, JsonOptions);
            if (store == null)
                return new TodoMemoStoreModel();

            store.Items ??= [];
            if (string.IsNullOrWhiteSpace(store.GlobalHotkeyKey))
                store.GlobalHotkeyKey = "M";

            return store;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"读取随手备忘数据失败 (路径: {StorageFilePath})", ex);
            return new TodoMemoStoreModel();
        }
    }

    public static void Save(TodoMemoStoreModel store)
    {
        try
        {
            string tempFile = StorageFilePath + ".tmp";
            string json = JsonSerializer.Serialize(store, JsonOptions);
            File.WriteAllText(tempFile, json);
            File.Move(tempFile, StorageFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"保存随手备忘数据失败 (路径: {StorageFilePath})", ex);
        }
    }
}
