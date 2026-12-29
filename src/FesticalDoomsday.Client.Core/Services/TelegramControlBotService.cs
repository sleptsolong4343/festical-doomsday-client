using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FesticalDoomsday.Client.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FesticalDoomsday.Client.Services;

public sealed class TelegramControlBotService : BackgroundService
{
    private sealed record CallbackAction(long UserId, string Action, string? Group);
    private sealed record ManagedAccount(string Path, AccountSession Session, bool Connected);
    private sealed record ResourceTotals(
        ulong WarehouseFood, ulong WarehouseWood, ulong WarehouseSteel, ulong WarehouseOil,
        ulong BagFood, ulong BagWood, ulong BagSteel, ulong BagOil, int KnownAccounts);
    private sealed class TransferState
    {
        public required string Group { get; init; }
        public required string Resource { get; set; }
        /// <summary>The amount in resource units; one million is 1,000,000 units.</summary>
        public ulong Units { get; set; }
        public ulong TargetId { get; set; }
    }
    private const int MaxDetailAccounts = 40;
    private const int MaxErrorReplyLength = 500;
    private static readonly TimeSpan BagRefreshWait = TimeSpan.FromMilliseconds(1500);
    private const string FarmResourcePrefix = "farm_res_";

    private readonly TelegramControlSettingsStore _settings;
    private readonly AccountStore _accounts;
    private readonly ITelegramControlBackend _backend;
    private readonly EventHub _events;
    private readonly ILogger<TelegramControlBotService> _logger;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(35) };
    private readonly ConcurrentDictionary<long, TransferState> _transfers = new();
    private readonly ConcurrentDictionary<long, string> _selectedGroups = new();
    private long _offset;

    public TelegramControlBotService(
        TelegramControlSettingsStore settings,
        AccountStore accounts,
        ITelegramControlBackend backend,
        EventHub events,
        ILogger<TelegramControlBotService> logger)
    {
        _settings = settings;
        _accounts = accounts;
        _backend = backend;
        _events = events;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var configuration = _settings.Current;
            if (string.IsNullOrWhiteSpace(configuration.BotToken))
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                continue;
            }

            try
            {
                var updates = await GetUpdates(configuration.BotToken, stoppingToken);
                foreach (var update in updates)
                {
                    var currentConfiguration = _settings.Current;
                    if (!string.Equals(currentConfiguration.BotToken, configuration.BotToken, StringComparison.Ordinal))
                    {
                        _offset = 0;
                        break;
                    }
                    configuration = currentConfiguration;
                    if (!update.TryGetProperty("update_id", out var updateIdElement) || !updateIdElement.TryGetInt64(out var updateId))
                        continue;
                    try
                    {
                        await HandleUpdate(configuration, update, stoppingToken);
                    }
                    catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                    {
                        // Any failure is reported, and the offset still advances so Telegram does not redeliver the same update forever.
                        ReportError($"update {updateId}", exception);
                    }
                    _offset = Math.Max(_offset, updateId + 1);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                ReportError("polling; retrying shortly", exception);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task<JsonElement[]> GetUpdates(string token, CancellationToken cancellationToken)
    {
        var uri = BotUri(token, $"getUpdates?offset={_offset}&timeout=25&allowed_updates=%5B%22message%22%2C%22callback_query%22%5D");
        using var response = await _http.GetAsync(uri, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Telegram getUpdates returned a non-success status.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        if (!document.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean() ||
            !document.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array)
            throw new JsonException("Telegram getUpdates response is invalid.");
        return result.EnumerateArray().Select(update => update.Clone()).ToArray();
    }

    private async Task HandleUpdate(TelegramControlConfiguration configuration, JsonElement update, CancellationToken cancellationToken)
    {
        if (update.TryGetProperty("message", out var message))
        {
            var fromId = ReadUserId(message, "from");
            var chatId = ReadChatId(message);
            if (fromId <= 0 || chatId == 0 || !IsAuthorized(configuration, fromId))
                return;
            var text = message.TryGetProperty("text", out var textElement) ? textElement.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(text))
                return;
            if (text.StartsWith('/'))
            {
                await OpenMenu(configuration, fromId, chatId, cancellationToken);
                return;
            }
            await HandleTransferInput(configuration, fromId, chatId, text, cancellationToken);
            return;
        }

        if (!update.TryGetProperty("callback_query", out var callback))
            return;
        var callbackId = callback.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
        var userId = ReadUserId(callback, "from");
        var data = callback.TryGetProperty("data", out var dataElement) ? dataElement.GetString() : null;
        if (userId <= 0 || string.IsNullOrEmpty(data) || !IsAuthorized(configuration, userId))
        {
            if (!string.IsNullOrEmpty(callbackId))
                await AnswerCallback(configuration.BotToken, callbackId!, string.Empty, cancellationToken);
            return;
        }

        // Callback data is stateless (action plus group token), so buttons keep working after a client restart.
        var separator = data.IndexOf(':');
        var action = separator < 0 ? data : data[..separator];
        var groupToken = separator < 0 ? null : data[(separator + 1)..];
        var group = groupToken is null ? null : ResolveGroup(configuration, userId, groupToken);
        if (groupToken is not null && group is null)
        {
            if (!string.IsNullOrEmpty(callbackId))
                await AnswerCallback(configuration.BotToken, callbackId!,
                    "Кнопка устарела или группа недоступна. Откройте меню командой /start.", cancellationToken);
            return;
        }

        if (!string.IsNullOrEmpty(callbackId))
            await AnswerCallback(configuration.BotToken, callbackId!, string.Empty, cancellationToken);
        var messageId = callback.TryGetProperty("message", out var callbackMessage) &&
                        callbackMessage.TryGetProperty("message_id", out var messageIdElement)
            ? messageIdElement.GetInt64()
            : 0;
        // Callback updates carry the chat inside the message; private chats use the user ID as chat ID.
        var chatIdFromCallback = ReadCallbackChatId(callback);
        if (chatIdFromCallback == 0)
            chatIdFromCallback = userId;
        try
        {
            await HandleCallback(configuration, new CallbackAction(userId, action, group), chatIdFromCallback, messageId,
                cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The user gets the reason and the menu keyboard back instead of a dead button.
            ReportError($"callback '{action}'", exception);
            var reason = exception.Message.Replace(configuration.BotToken, "***", StringComparison.Ordinal);
            if (reason.Length > MaxErrorReplyLength)
                reason = reason[..MaxErrorReplyLength] + "…";
            await SendText(configuration.BotToken, chatIdFromCallback,
                $"⚠️ Ошибка при действии «{action}»: {reason}\nПодробности также записаны в консоль клиента.",
                group is null ? MenuKeyboard() : MainKeyboard(group), cancellationToken);
        }
    }

    private async Task HandleCallback(TelegramControlConfiguration configuration, CallbackAction callback,
        long chatId, long messageId, CancellationToken cancellationToken)
    {
        switch (callback.Action)
        {
            case "menu":
                await OpenMenu(configuration, callback.UserId, chatId, cancellationToken, messageId);
                return;
            case "groups":
                await ShowGroups(configuration, callback.UserId, chatId, cancellationToken, messageId);
                return;
        }

        if (callback.Group is null || !CanAccessGroup(configuration, callback.UserId, callback.Group))
            return;

        switch (callback.Action)
        {
            case "group":
            case "summary":
            case "back":
                await ShowMainMenu(configuration.BotToken, callback.UserId, chatId, messageId, callback.Group,
                    null, cancellationToken);
                return;
            case "accounts":
                await ShowAccounts(configuration.BotToken, callback.UserId, chatId, messageId, callback.Group,
                    cancellationToken);
                return;
            case "resources":
                await ShowResources(configuration.BotToken, callback.UserId, chatId, messageId, callback.Group,
                    cancellationToken);
                return;
            case "farm_resource_menu":
                await ShowFarmResourceMenu(configuration.BotToken, callback.UserId, chatId, messageId,
                    callback.Group, cancellationToken);
                return;
            case "transfer_resource":
                await BeginTransfer(configuration.BotToken, callback.UserId, chatId, messageId,
                    callback.Group, cancellationToken);
                return;
            case "resource_food":
            case "resource_wood":
            case "resource_steel":
            case "resource_oil":
            case "resource_all":
                await SelectTransferResource(configuration.BotToken, callback.UserId, chatId, messageId,
                    callback.Group, callback.Action[9..], cancellationToken);
                return;
            case "transfer_confirm":
                await ConfirmTransfer(configuration, callback.UserId, chatId, messageId, callback.Group, cancellationToken);
                return;
            case "transfer_cancel":
                _transfers.TryRemove(callback.UserId, out _);
                await ShowMainMenu(configuration.BotToken, callback.UserId, chatId, messageId, callback.Group,
                    "Отправка отменена.", cancellationToken);
                return;
            default:
                await RunGroupAction(configuration, callback, chatId, messageId, cancellationToken);
                return;
        }
    }

    private async Task ShowGroups(TelegramControlConfiguration configuration, long userId, long chatId,
        CancellationToken cancellationToken, long messageId = 0)
    {
        var groups = AvailableGroups(configuration, userId);
        var rows = new List<object[]>();
        foreach (var group in groups)
            rows.Add([Button("group", group, GroupTitle(group))]);
        if (IsSuperAdmin(configuration, userId))
            rows.Add([Button("group", "*", "Все группы")]);
        if (rows.Count == 0)
        {
            await SendOrEdit(configuration.BotToken, chatId, messageId,
                "Нет назначенных групп аккаунтов.", MenuKeyboard(), cancellationToken);
            return;
        }
        await SendOrEdit(configuration.BotToken, chatId, messageId, "Выберите группу аккаунтов:",
            new { inline_keyboard = rows }, cancellationToken);
    }

    private async Task OpenMenu(TelegramControlConfiguration configuration, long userId, long chatId,
        CancellationToken cancellationToken, long messageId = 0)
    {
        if (_selectedGroups.TryGetValue(userId, out var group) && CanAccessGroup(configuration, userId, group))
        {
            await ShowMainMenu(configuration.BotToken, userId, chatId, messageId, group, null, cancellationToken);
            return;
        }
        _selectedGroups.TryRemove(userId, out _);
        await ShowGroups(configuration, userId, chatId, cancellationToken, messageId);
    }

    private async Task ShowMainMenu(string token, long userId, long chatId, long messageId, string group,
        string? notice, CancellationToken cancellationToken)
    {
        _selectedGroups[userId] = group;
        var accounts = GetManagedAccounts(group);
        var plans = accounts.Select(account => LoadFarmSettings(account.Path)).ToList();
        var connected = accounts.Count(account => account.Connected);
        var farming = plans.Count(plan => plan.Enabled);
        var reconnect = plans.Count(plan => plan.AutoDisconnectNextFarm);
        var resources = await ReadFreshResourceTotals(accounts, cancellationToken);
        var summary = new List<string>
        {
            $"Группа: {GroupTitle(group)}",
            $"Аккаунтов: {accounts.Count}",
            $"Подключено: {connected}",
            $"Фармят: {farming}",
            $"Автопереподключение {reconnect}/{accounts.Count}",
            $"Всего ресурсов (млн; известно по {resources.KnownAccounts}/{accounts.Count}): " +
            $"еда {FormatResourceMillions(Add(resources.WarehouseFood, resources.BagFood))} · " +
            $"дерево {FormatResourceMillions(Add(resources.WarehouseWood, resources.BagWood))} · " +
            $"сталь {FormatResourceMillions(Add(resources.WarehouseSteel, resources.BagSteel))} · " +
            $"нефть {FormatResourceMillions(Add(resources.WarehouseOil, resources.BagOil))}"
        };
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(notice))
        {
            lines.Add(notice);
            lines.Add(string.Empty);
        }
        lines.AddRange(summary);
        await SendOrEdit(token, chatId, messageId, string.Join("\n", lines),
            MainKeyboard(group), cancellationToken);
    }

    private async Task ShowAccounts(string token, long userId, long chatId, long messageId, string group,
        CancellationToken cancellationToken)
    {
        _selectedGroups[userId] = group;
        var accounts = GetManagedAccounts(group);
        var lines = new List<string> { $"Аккаунты группы «{GroupTitle(group)}» ({accounts.Count}):" };
        var shown = 0;
        foreach (var account in accounts)
        {
            if (shown == MaxDetailAccounts)
                break;
            var plan = LoadFarmSettings(account.Path);
            lines.Add($"• {account.Session.Name}: {(account.Connected ? "в сети" : "не в сети")}, " +
                      $"фарм {(plan.Enabled ? "ВКЛ" : "ВЫКЛ")}, " +
                      $"переподключение {(plan.AutoDisconnectNextFarm ? "ВКЛ" : "ВЫКЛ")}");
            shown++;
        }
        if (accounts.Count > shown)
            lines.Add($"… и ещё {accounts.Count - shown}");
        await SendOrEdit(token, chatId, messageId, string.Join("\n", lines),
            MainKeyboard(group), cancellationToken);
    }

    private async Task ShowResources(string token, long userId, long chatId, long messageId, string group,
        CancellationToken cancellationToken)
    {
        _selectedGroups[userId] = group;
        var accounts = GetManagedAccounts(group);
        var resources = await ReadFreshResourceTotals(accounts, cancellationToken);
        var warehouseTotal = Add(Add(Add(resources.WarehouseFood, resources.WarehouseWood), resources.WarehouseSteel), resources.WarehouseOil);
        var bagTotal = Add(Add(Add(resources.BagFood, resources.BagWood), resources.BagSteel), resources.BagOil);
        var lines = new List<string>
        {
            $"Ресурсы группы «{GroupTitle(group)}» (млн; известно по {resources.KnownAccounts}/{accounts.Count}):",
            $"Склад: еда {FormatResourceMillions(resources.WarehouseFood)} · дерево {FormatResourceMillions(resources.WarehouseWood)} · " +
            $"сталь {FormatResourceMillions(resources.WarehouseSteel)} · нефть {FormatResourceMillions(resources.WarehouseOil)}",
            $"Рюкзак: еда {FormatResourceMillions(resources.BagFood)} · дерево {FormatResourceMillions(resources.BagWood)} · " +
            $"сталь {FormatResourceMillions(resources.BagSteel)} · нефть {FormatResourceMillions(resources.BagOil)}",
            $"Итого: {FormatResourceMillions(Add(warehouseTotal, bagTotal))} млн " +
            $"(склад {FormatResourceMillions(warehouseTotal)}, рюкзак {FormatResourceMillions(bagTotal)})"
        };
        await SendOrEdit(token, chatId, messageId, string.Join("\n", lines),
            MainKeyboard(group), cancellationToken);
    }

    private async Task ShowFarmResourceMenu(string token, long userId, long chatId, long messageId, string group,
        CancellationToken cancellationToken)
    {
        _selectedGroups[userId] = group;
        var rows = new List<object[]>();
        rows.Add([Button("farm_res_food", group, "Еда"), Button("farm_res_wood", group, "Дерево")]);
        rows.Add([Button("farm_res_steel", group, "Сталь"), Button("farm_res_oil", group, "Нефть")]);
        rows.Add([Button("farm_res_auto", group, "Авто/Все")]);
        rows.Add([Button("summary", group, "↩️ Назад")]);
        await SendOrEdit(token, chatId, messageId,
            $"Выберите ресурс фарма для всех аккаунтов группы «{GroupTitle(group)}»:",
            new { inline_keyboard = rows }, cancellationToken);
    }

    private static object MainKeyboard(string group)
    {
        var rows = new List<object[]>();
        rows.Add([Button("summary", group, "📊 Сводка"), Button("accounts", group, "👥 Аккаунты")]);
        rows.Add([Button("resources", group, "💰 Ресурсы"), Button("transfer_resource", group, "📨 Отправить ресурс")]);
        rows.Add([Button("farm_start", group, "▶️ Фарм ВКЛ"), Button("farm_stop", group, "⏸ Фарм ВЫКЛ")]);
        rows.Add([Button("farm_resource_menu", group, "⛏ Выбрать ресурс фарма")]);
        rows.Add([Button("connect", group, "🔌 Подключить"), Button("disconnect", group, "⏻ Отключить")]);
        rows.Add([Button("reconnect_toggle", group, "🔄 Вкл/выкл автопереподключение")]);
        rows.Add([Button("help_fast", group, "🤝 Помощь: быстро"), Button("help_human", group, "👤 Помощь: человек")]);
        rows.Add([Button("groups", null, "↩️ Выбрать группу")]);
        return new { inline_keyboard = rows };
    }

    private async Task<ResourceTotals> ReadFreshResourceTotals(IReadOnlyList<ManagedAccount> accounts,
        CancellationToken cancellationToken)
    {
        // The bag reply arrives asynchronously through the event stream, so wait briefly before reading the cache.
        var requested = 0;
        foreach (var account in accounts.Where(item => item.Connected))
        {
            if (_backend.TrySend(new { action = "bag_items", account = account.Path }))
                requested++;
        }
        if (requested > 0)
            await Task.Delay(BagRefreshWait, cancellationToken);
        return ReadResourceTotals(accounts);
    }

    private async Task RunGroupAction(TelegramControlConfiguration configuration, CallbackAction callback,
        long chatId, long messageId, CancellationToken cancellationToken)
    {
        var group = callback.Group!;
        var accounts = GetManagedAccounts(group);
        if (accounts.Count == 0)
        {
            await ShowMainMenu(configuration.BotToken, callback.UserId, chatId, messageId, group,
                "⚠️ В выбранной группе нет аккаунтов.", cancellationToken);
            return;
        }

        var action = callback.Action;
        if (action == "reconnect_toggle")
        {
            var allEnabled = accounts.All(account => LoadFarmSettings(account.Path).AutoDisconnectNextFarm);
            action = allEnabled ? "reconnect_off" : "reconnect_on";
        }

        var accepted = 0;
        if (action is "help_fast" or "help_human")
        {
            var mode = action == "help_fast" ? "fast" : "human";
            foreach (var account in accounts)
            {
                if (account.Connected)
                {
                    if (_backend.TrySend(new { action = "alliance_help_mode", account = account.Path, mode }))
                        accepted++;
                }
                else
                {
                    account.Session.AllianceHelpMode = mode;
                    accepted++;
                }
            }
        }
        else
        {
            var targets = action switch
            {
                "connect" => accounts.Where(account => !account.Connected).ToList(),
                "disconnect" or "farm_start" or "farm_stop" => accounts.Where(account => account.Connected).ToList(),
                _ => accounts
            };
            var planOnly = action is "reconnect_on" or "reconnect_off" || action.StartsWith(FarmResourcePrefix, StringComparison.Ordinal);
            foreach (var account in targets)
            {
                object? command;
                try
                {
                    command = BuildAccountCommand(account, action);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // One account with an unreadable or unwritable plan file must not abort the whole group action.
                    ReportError($"building '{action}' for {account.Session.Name}", exception);
                    continue;
                }
                if (command is null)
                    continue;
                // Plans for disconnected accounts are persisted by BuildFarmPlanCommand and applied on reconnect.
                if (planOnly && !account.Connected)
                    accepted++;
                else if (_backend.TrySend(command))
                    accepted++;
            }
        }

        var notice = action switch
        {
            "connect" => $"Подключение поставлено в очередь для {accepted} аккаунтов.",
            "disconnect" => $"Отключение поставлено в очередь для {accepted} аккаунтов.",
            "farm_start" => $"Запуск Auto Farm принят для {accepted} аккаунтов с сохранённым планом.",
            "farm_stop" => $"Остановка Auto Farm принята для {accepted} аккаунтов.",
            "reconnect_on" => $"Автопереподключение включено для {accepted} аккаунтов.",
            "reconnect_off" => $"Автопереподключение выключено для {accepted} аккаунтов.",
            "help_fast" => $"Помощь: быстро применена к {accepted} аккаунтам.",
            "help_human" => $"Помощь: человек применена к {accepted} аккаунтам.",
            _ when action.StartsWith(FarmResourcePrefix, StringComparison.Ordinal) =>
                $"Ресурс фарма «{ResourceLabel(action[FarmResourcePrefix.Length..])}» применён к {accepted} аккаунтам.",
            _ => "Команда обработана."
        };
        await ShowMainMenu(configuration.BotToken, callback.UserId, chatId, messageId, group, $"✅ {notice}",
            cancellationToken);
    }

    private static object? BuildAccountCommand(ManagedAccount account, string action)
    {
        if (action.StartsWith(FarmResourcePrefix, StringComparison.Ordinal))
            return BuildFarmPlanCommand(account.Path, action);
        switch (action)
        {
            case "connect":
                return new { action = "connect", account = account.Path, capture_path = account.Path,
                    custom_server_host = account.Session.UseCustomServer ? account.Session.CustomServerHost : null };
            case "disconnect":
                return new { action = "disconnect", account = account.Path };
            case "farm_start":
            case "farm_stop":
            case "reconnect_on":
            case "reconnect_off":
                return BuildFarmPlanCommand(account.Path, action);
            default:
                return null;
        }
    }

    private static object BuildFarmPlanCommand(string accountPath, string action)
    {
        var settings = LoadFarmSettings(accountPath);
        var enable = action == "farm_start";
        if (action is "farm_start" or "farm_stop")
            settings.Enabled = enable;
        if (action is "reconnect_on" or "reconnect_off")
            settings.AutoDisconnectNextFarm = action == "reconnect_on";
        if (action.StartsWith(FarmResourcePrefix, StringComparison.Ordinal))
            ApplyFarmResource(settings, action[FarmResourcePrefix.Length..]);
        var store = new AutoFarmPlanStore(AutoFarmPlanStore.PathFor(AccountStore.DefaultRegistryPath));
        store.Save(AutoFarmPlanStore.KeyFor(accountPath), settings);
        var plan = new JsonObject
        {
            ["enabled"] = settings.Enabled,
            ["slot_limit"] = AutoFarmSettings.MaxSlots,
            ["activate_all_open_slots"] = enable,
            ["castle_level"] = settings.CastleLevel,
            ["vip_bonus"] = settings.VipBonus,
            ["human_simulate"] = settings.HumanSimulate,
            ["developer_mode"] = settings.DeveloperMode,
            ["auto_disconnect_next_farm"] = settings.AutoDisconnectNextFarm,
            ["slots"] = new JsonArray(settings.Slots.Select((slot, index) => (JsonNode)new JsonObject
            {
                ["index"] = index,
                ["enabled"] = slot.Enabled,
                ["resource"] = slot.Resource,
                ["node_level"] = slot.NodeLevel,
                ["hero1"] = slot.Hero1,
                ["hero2"] = slot.Hero2,
                ["vehicle_id"] = slot.VehicleId,
                ["troop_id"] = slot.TroopId,
                ["troop_count"] = JsonValue.Create(slot.TroopCount),
                ["target_percent"] = slot.TargetPercent
            }).ToArray())
        };
        return new { action = "farm_plan", account = accountPath, plan };
    }

    private async Task BeginTransfer(string token, long userId, long chatId, long messageId,
        string group, CancellationToken cancellationToken)
    {
        _transfers[userId] = new TransferState { Group = group, Resource = string.Empty };
        var rows = new List<object[]>();
        rows.Add([Button("resource_food", group, "Еда"), Button("resource_wood", group, "Дерево")]);
        rows.Add([Button("resource_steel", group, "Сталь"), Button("resource_oil", group, "Нефть")]);
        rows.Add([Button("resource_all", group, "Все ресурсы")]);
        rows.Add([Button("transfer_cancel", group, "Отмена"), Button("back", group, "Назад")]);
        await SendOrEdit(token, chatId, messageId, "Выберите ресурс для отправки",
            new { inline_keyboard = rows }, cancellationToken);
    }

    private async Task SelectTransferResource(string token, long userId, long chatId, long messageId,
        string group, string resource, CancellationToken cancellationToken)
    {
        if (!_transfers.TryGetValue(userId, out var transfer) || transfer.Group != group)
            return;
        transfer.Resource = resource;
        await SendOrEdit(token, chatId, messageId,
            $"Выбран ресурс: {ResourceLabel(resource)}. Отправьте количество в миллионах, например 15.5 или 15,5:",
            TransferCancelKeyboard(group), cancellationToken);
    }

    private async Task HandleTransferInput(TelegramControlConfiguration configuration, long userId,
        long chatId, string text, CancellationToken cancellationToken)
    {
        if (!_transfers.TryGetValue(userId, out var transfer) || !CanAccessGroup(configuration, userId, transfer.Group))
            return;
        if (transfer.Resource.Length == 0)
            return;
        if (transfer.Units == 0)
        {
            if (!TryParseMillions(text, out var units))
            {
                await SendText(configuration.BotToken, chatId,
                    "Введите количество в миллионах больше нуля, например 15.5 или 15,5 (не больше 6 знаков после запятой).",
                    TransferCancelKeyboard(transfer.Group), cancellationToken);
                return;
            }
            transfer.Units = units;
            await SendText(configuration.BotToken, chatId, "Введите ID игрока-получателя:",
                TransferCancelKeyboard(transfer.Group), cancellationToken);
            return;
        }
        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var targetId) || targetId == 0)
        {
            await SendText(configuration.BotToken, chatId, "ID получателя должен быть положительным числом.",
                TransferCancelKeyboard(transfer.Group), cancellationToken);
            return;
        }

        transfer.TargetId = targetId;
        var row = new object[]
        {
            Button("transfer_confirm", transfer.Group, "Подтвердить отправку"),
            Button("transfer_cancel", transfer.Group, "Отмена")
        };
        await SendText(configuration.BotToken, chatId,
            $"Подтвердите: {ResourceLabel(transfer.Resource)} — {FormatMillions(transfer.Units)} млн. получателю {transfer.TargetId:N0}, группа «{GroupTitle(transfer.Group)}».",
            new { inline_keyboard = new[] { row } }, cancellationToken);
    }

    private async Task ConfirmTransfer(TelegramControlConfiguration configuration, long userId,
        long chatId, long messageId, string group, CancellationToken cancellationToken)
    {
        if (!_transfers.TryRemove(userId, out var transfer))
        {
            await ShowMainMenu(configuration.BotToken, userId, chatId, messageId, group,
                "⚠️ Сессия отправки устарела (возможен перезапуск). Начните отправку заново.", cancellationToken);
            return;
        }
        if (!CanAccessGroup(configuration, userId, transfer.Group))
            return;
        var accounts = GetManagedAccounts(transfer.Group)
            .Where(account => account.Connected)
            .Select(account => account.Path)
            .ToArray();
        if (accounts.Length == 0)
        {
            await ShowMainMenu(configuration.BotToken, userId, chatId, messageId, transfer.Group,
                "Нет подключённых аккаунтов в выбранной группе.", cancellationToken);
            return;
        }

        var command = new
        {
            action = "transport_bulk_start",
            accounts,
            target_id = transfer.TargetId,
            food_amount = transfer.Resource is "food" or "all" ? transfer.Units : 0UL,
            wood_amount = transfer.Resource is "wood" or "all" ? transfer.Units : 0UL,
            steel_amount = transfer.Resource is "steel" or "all" ? transfer.Units : 0UL,
            oil_amount = transfer.Resource is "oil" or "all" ? transfer.Units : 0UL,
            use_bag_resources = true
        };
        var subscription = _events.Subscribe();
        if (!_backend.TrySend(command))
        {
            subscription.Dispose();
            await ShowMainMenu(configuration.BotToken, userId, chatId, messageId, transfer.Group,
                "Не удалось запустить массовую отправку: локальный BackendService недоступен.", cancellationToken);
            return;
        }
        await ShowMainMenu(configuration.BotToken, userId, chatId, messageId, transfer.Group,
            $"Массовая отправка запущена для {accounts.Length} аккаунтов. Сообщу результат по завершении.",
            cancellationToken);
        _ = NotifyBulkCompletion(configuration.BotToken, chatId, transfer.Group, transfer.TargetId, subscription, cancellationToken);
    }

    private async Task NotifyBulkCompletion(string token, long chatId, string group, ulong targetId,
        EventSubscription subscription, CancellationToken cancellationToken)
    {
        ulong food = 0, wood = 0, steel = 0, oil = 0;
        var failures = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            while (await subscription.Reader.WaitToReadAsync(cancellationToken))
            {
                while (subscription.Reader.TryRead(out var line))
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    var eventType = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
                    if (eventType == "transport_result")
                    {
                        if (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
                        {
                            var reason = TransportFailureText(root);
                            failures[reason] = failures.GetValueOrDefault(reason) + 1;
                        }
                        continue;
                    }
                    if (eventType != "transport_bulk_state" || !root.TryGetProperty("state", out var state))
                        continue;
                    if (root.TryGetProperty("account", out _))
                    {
                        food = Add(food, ReadUInt(root, "food_sent"));
                        wood = Add(wood, ReadUInt(root, "wood_sent"));
                        steel = Add(steel, ReadUInt(root, "steel_sent"));
                        oil = Add(oil, ReadUInt(root, "oil_sent"));
                        continue;
                    }
                    var stateName = state.GetString();
                    if (stateName == "completed")
                    {
                        var count = root.TryGetProperty("accounts", out var accounts) && accounts.TryGetInt32(out var parsed)
                            ? parsed : 0;
                        var failureLines = failures.Count == 0
                            ? string.Empty
                            : "\nОтказы:\n" + string.Join("\n", failures.Select(pair => $"— {pair.Key} (×{pair.Value})"));
                        await SendText(token, chatId,
                            $"✅ Массовая отправка завершена. Обработано аккаунтов: {count}. Получатель: {targetId:N0}.\n" +
                            $"Доставлено: еда {FormatMillions(food)}, дерево {FormatMillions(wood)}, сталь {FormatMillions(steel)}, нефть {FormatMillions(oil)} млн." +
                            failureLines,
                            MainKeyboard(group), cancellationToken);
                        return;
                    }
                    if (stateName is "no_accounts" or "stopped")
                    {
                        await SendText(token, chatId,
                            "⚠️ Массовая отправка не выполнена: нет подключённых аккаунтов или операция остановлена.",
                            MainKeyboard(group), cancellationToken);
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            ReportError("bulk transport notification", exception);
        }
        finally
        {
            subscription.Dispose();
        }
    }

    private static object TransferCancelKeyboard(string group) => new
    {
        inline_keyboard = new[]
        {
            new[] { Button("transfer_cancel", group, "Отмена") }
        }
    };

    private static object MenuKeyboard() => new
    {
        inline_keyboard = new[]
        {
            new[] { Button("menu", null, "Меню") }
        }
    };

    // callback_data is stateless (action[:groupToken]) so buttons keep working after a client restart.
    private static object Button(string action, string? group, string label)
    {
        var callbackData = group is null ? action : $"{action}:{GroupToken(group)}";
        return new { text = label, callback_data = callbackData };
    }

    private static string GroupToken(string group)
    {
        if (group == TelegramGroupCatalog.AllAccountsKey)
            return "all";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(group.ToLowerInvariant()));
        return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    private string? ResolveGroup(TelegramControlConfiguration configuration, long userId, string token)
    {
        var candidates = AvailableGroups(configuration, userId).ToList();
        if (IsSuperAdmin(configuration, userId))
            candidates.Add(TelegramGroupCatalog.AllAccountsKey);
        return candidates.FirstOrDefault(group => GroupToken(group) == token);
    }

    private async Task AnswerCallback(string token, string callbackId, string text, CancellationToken cancellationToken)
    {
        try
        {
            await TelegramPost(token, "answerCallbackQuery", new { callback_query_id = callbackId, text }, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Telegram rejects answers to queries older than about 15 seconds; the button action must still run.
            ReportError("answerCallbackQuery", exception);
        }
    }

    private async Task SendText(string token, long chatId, string text, object? keyboard, CancellationToken cancellationToken)
    {
        var payload = new { chat_id = chatId, text, reply_markup = keyboard };
        try
        {
            await TelegramPost(token, "sendMessage", payload, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            ReportError($"sendMessage to chat {chatId}", exception);
        }
    }

    private void ReportError(string operation, Exception exception)
    {
        // The token is never part of these messages, so the console can show them safely.
        _logger.LogError("Telegram bot {Operation} failed: {ErrorType}", operation, exception.GetType().Name);
        Console.Error.WriteLine($"[Telegram] {operation} failed: {exception.GetType().Name}: {exception.Message}");
    }

    private async Task SendOrEdit(string token, long chatId, long messageId, string text,
        object keyboard, CancellationToken cancellationToken)
    {
        if (messageId <= 0)
        {
            await SendText(token, chatId, text, keyboard, cancellationToken);
            return;
        }
        try
        {
            await TelegramPost(token, "editMessageText", new
            {
                chat_id = chatId,
                message_id = messageId,
                text,
                reply_markup = keyboard
            }, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Identical text means the menu is already up to date; otherwise the old message is gone or uneditable.
            if (exception.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
                return;
            ReportError("editMessageText; sending a new menu message", exception);
            await SendText(token, chatId, text, keyboard, cancellationToken);
        }
    }

    private async Task TelegramPost(string token, string method, object payload, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(BotUri(token, method), payload, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Telegram {method} returned HTTP {(int)response.StatusCode}: {body}");
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            throw new HttpRequestException($"Telegram {method} returned an unsuccessful response: {body}");
    }

    private static Uri BotUri(string token, string method) =>
        new($"https://api.telegram.org/bot{token}/{method}");

    private bool IsAuthorized(TelegramControlConfiguration configuration, long userId) =>
        IsSuperAdmin(configuration, userId) || configuration.GroupManagerIds.Values.Any(ids => ids.Contains(userId));

    private static bool IsSuperAdmin(TelegramControlConfiguration configuration, long userId) =>
        configuration.SuperAdminIds.Contains(userId);

    private static bool CanAccessGroup(TelegramControlConfiguration configuration, long userId, string group) =>
        IsSuperAdmin(configuration, userId) ||
        (configuration.GroupManagerIds.TryGetValue(group, out var ids) && ids.Contains(userId));

    private IReadOnlyList<string> AvailableGroups(TelegramControlConfiguration configuration, long userId)
    {
        if (IsSuperAdmin(configuration, userId))
            return TelegramGroupCatalog.Rows(GetManagedAccounts(TelegramGroupCatalog.AllAccountsKey).Select(account => account.Session))
                .Select(row => row.Key)
                .Where(group => group != TelegramGroupCatalog.AllAccountsKey)
                .ToArray();
        return configuration.GroupManagerIds
            .Where(pair => pair.Value.Contains(userId))
            .Select(pair => pair.Key)
            .OrderBy(group => group, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private List<ManagedAccount> GetManagedAccounts(string group)
    {
        var result = new List<ManagedAccount>();
        foreach (var path in _accounts.Load())
        {
            AccountSession session;
            try { session = new AccountSession(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                continue;
            }
            if (!TelegramGroupCatalog.Matches(session, group))
                continue;
            result.Add(new ManagedAccount(path, session, _backend.IsConnected(path)));
        }
        return result;
    }

    private ResourceTotals ReadResourceTotals(IReadOnlyList<ManagedAccount> accounts)
    {
        var names = accounts.Select(account => account.Path).ToHashSet(PathComparer());
        var baseByAccount = new Dictionary<string, (ulong Food, ulong Wood, ulong Steel, ulong Oil)>(PathComparer());
        var bagByAccount = new Dictionary<string, (ulong Food, ulong Wood, ulong Steel, ulong Oil)>(PathComparer());
        foreach (var line in _events.GetRecent(EventHub.MaxRecentEvents))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("account", out var accountElement) || accountElement.ValueKind != JsonValueKind.String)
                    continue;
                var accountPath = accountElement.GetString() ?? string.Empty;
                if (!names.Contains(accountPath) || !root.TryGetProperty("known", out var known) ||
                    known.ValueKind != JsonValueKind.True)
                    continue;
                var eventType = root.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
                    ? typeElement.GetString()
                    : null;
                if (eventType == "player_base")
                {
                    baseByAccount[accountPath] = (ReadUInt(root, "food"), ReadUInt(root, "wood"),
                        ReadUInt(root, "steel"), ReadUInt(root, "oil"));
                }
                else if (eventType == "bag_items" && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    ulong currentFood = 0, currentWood = 0, currentSteel = 0, currentOil = 0;
                    foreach (var item in items.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var itemId) ||
                            !itemId.TryGetUInt32(out var parsedId) ||
                            !item.TryGetProperty("count", out var countElement) || !countElement.TryGetUInt64(out var count))
                            continue;
                        var definition = ItemCatalog.Find(parsedId);
                        if (definition is not { Usable: true, Resource: { } resource })
                            continue;
                        var amount = count > ulong.MaxValue / definition.Amount ? ulong.MaxValue : count * definition.Amount;
                        switch (resource.ToLowerInvariant())
                        {
                            case "food": currentFood = Add(currentFood, amount); break;
                            case "wood": currentWood = Add(currentWood, amount); break;
                            case "steel": currentSteel = Add(currentSteel, amount); break;
                            case "oil": currentOil = Add(currentOil, amount); break;
                        }
                    }
                    bagByAccount[accountPath] = (currentFood, currentWood, currentSteel, currentOil);
                }
            }
            catch (JsonException)
            {
            }
        }
        ulong warehouseFood = 0, warehouseWood = 0, warehouseSteel = 0, warehouseOil = 0;
        ulong bagFood = 0, bagWood = 0, bagSteel = 0, bagOil = 0;
        foreach (var account in names)
        {
            if (baseByAccount.TryGetValue(account, out var stored))
            {
                warehouseFood = Add(warehouseFood, stored.Food);
                warehouseWood = Add(warehouseWood, stored.Wood);
                warehouseSteel = Add(warehouseSteel, stored.Steel);
                warehouseOil = Add(warehouseOil, stored.Oil);
            }
            if (bagByAccount.TryGetValue(account, out var bag))
            {
                bagFood = Add(bagFood, bag.Food);
                bagWood = Add(bagWood, bag.Wood);
                bagSteel = Add(bagSteel, bag.Steel);
                bagOil = Add(bagOil, bag.Oil);
            }
        }
        var knownAccounts = names.Count(account => baseByAccount.ContainsKey(account) || bagByAccount.ContainsKey(account));
        return new ResourceTotals(warehouseFood, warehouseWood, warehouseSteel, warehouseOil,
            bagFood, bagWood, bagSteel, bagOil, knownAccounts);
    }

    private static ulong ReadUInt(JsonElement value, string property) =>
        value.TryGetProperty(property, out var element) && element.TryGetUInt64(out var result) ? result : 0;

    private static ulong Add(ulong left, ulong right) => left > ulong.MaxValue - right ? ulong.MaxValue : left + right;

    private static long ReadUserId(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var user) && user.TryGetProperty("id", out var id) && id.TryGetInt64(out var result)
            ? result : 0;

    private static long ReadChatId(JsonElement message) =>
        message.TryGetProperty("chat", out var chat) && chat.TryGetProperty("id", out var id) && id.TryGetInt64(out var result)
            ? result : 0;

    private static long ReadCallbackChatId(JsonElement callback) =>
        callback.TryGetProperty("message", out var message) ? ReadChatId(message) : 0;

    private static string ResourceLabel(string resource) => resource switch
    {
        "food" => "еда",
        "wood" => "дерево",
        "steel" => "сталь",
        "oil" => "нефть",
        "all" => "все ресурсы",
        "auto" => "авто/все",
        _ => resource
    };

    private static AutoFarmSettings LoadFarmSettings(string accountPath)
    {
        var settings = new AutoFarmSettings();
        var store = new AutoFarmPlanStore(AutoFarmPlanStore.PathFor(AccountStore.DefaultRegistryPath));
        store.LoadInto(AutoFarmPlanStore.KeyFor(accountPath), settings);
        return settings;
    }

    private static void ApplyFarmResource(AutoFarmSettings settings, string resource)
    {
        // "auto" rotates food/wood/steel/oil across slots so one account gathers every resource type.
        for (var index = 0; index < settings.Slots.Count; index++)
        {
            settings.Slots[index].Resource = resource switch
            {
                "food" => 1u,
                "wood" => 2u,
                "steel" => 3u,
                "oil" => 4u,
                _ => (uint)(index % 4 + 1)
            };
        }
    }

    private static string TransportFailureText(JsonElement root)
    {
        var reason = root.TryGetProperty("reason", out var reasonElement) && reasonElement.ValueKind == JsonValueKind.String
            ? reasonElement.GetString()
            : null;
        switch (reason)
        {
            case "offline": return "аккаунт не подключён";
            case "bad_target": return "некорректный ID получателя";
            case "bad_amount": return "некорректное количество";
            case "bad_resource": return "этот ресурс нельзя передать";
            case "no_trading_post": return "нет Торгового поста";
            case "target_not_found": return "получатель не найден";
            case "self_target": return "нельзя отправить ресурсы самому себе";
            case "insufficient_balance": return "недостаточно ресурсов на складе";
            case "city_unknown": return "город ещё не загружен";
            case "unknown_level": return "уровень Торгового поста не определён";
            case "over_capacity": return "превышена вместимость каравана";
            case "send_failed": return "сервер не принял отправку";
        }
        var code = root.TryGetProperty("error_code", out var codeElement) && codeElement.TryGetInt32(out var parsed)
            ? parsed : 0;
        return code > 0 ? $"сервер отклонил отправку, код {code}" : "отправка не выполнена";
    }

    private static bool TryParseMillions(string text, out ulong units)
    {
        units = 0;
        var normalized = text.Trim().Replace(',', '.');
        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var millions))
            return false;
        if (millions <= 0 || decimal.Round(millions, 6) != millions || millions > ulong.MaxValue / 1_000_000m)
            return false;
        units = (ulong)(millions * 1_000_000m);
        return true;
    }

    private static string FormatMillions(ulong units) =>
        (units / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture);

    // The resource overview uses two decimals; transfer amounts keep exact precision via FormatMillions.
    private static string FormatResourceMillions(ulong units) =>
        (units / 1_000_000m).ToString("0.00", CultureInfo.InvariantCulture);

    private static string GroupTitle(string group) => group == "*" ? "все группы" : group;

    private static StringComparer PathComparer() => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), PathComparer() == StringComparer.OrdinalIgnoreCase
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
