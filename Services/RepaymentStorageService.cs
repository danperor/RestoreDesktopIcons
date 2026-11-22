using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using RestoreDesktopIcons.Models;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 信用守护配置与周期状态原子持久化服务
/// </summary>
public static class RepaymentStorageService
{
    private static readonly string StorageFilePath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "repayment_reminders.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    public static RepaymentStoreModel Load()
    {
        if (!File.Exists(StorageFilePath))
            return new RepaymentStoreModel();

        try
        {
            string json = File.ReadAllText(StorageFilePath);
            var store = JsonSerializer.Deserialize<RepaymentStoreModel>(json, JsonOptions);
            if (store == null)
                return new RepaymentStoreModel();

            store.Items ??= [];
            store.CycleStates ??= new Dictionary<string, RepaymentCycleStateModel>(StringComparer.OrdinalIgnoreCase);
            return store;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"读取信用守护数据失败 (路径: {StorageFilePath})", ex);
            return new RepaymentStoreModel();
        }
    }

    public static void Save(RepaymentStoreModel store)
    {
        try
        {
            RepaymentScheduleCalculator.PruneOldCycleStates(store, DateOnly.FromDateTime(DateTime.Now));

            string tempFile = StorageFilePath + ".tmp";
            string json = JsonSerializer.Serialize(store, JsonOptions);
            File.WriteAllText(tempFile, json);
            File.Move(tempFile, StorageFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"保存信用守护数据失败 (路径: {StorageFilePath})", ex);
        }
    }
}
