using System.Globalization;
using System.Net.Http.Json;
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
    private sealed class TransferState
    {
        public required string Group { get; init; }
        public required string Resource { get; set; }
        public ulong Millions { get; set; }
        public ulong TargetId { get; set; }
    }

    private readonly TelegramControlSettingsStore _settings;
    private readonly AccountStore _accounts;
    private readonly ITelegramControlBackend _backend;
    private readonly EventHub _events;
    private readonly ILogger<TelegramControlBotService> _logger;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(35) };
    private readonly object _callbackLock = new();
    private readonly Dictionary<string, CallbackAction> _callbacks = new(StringComparer.Ordinal);
    private readonly Dictionary<long, TransferState> _transfers = new();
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
                    await HandleUpdate(configuration, update, stoppingToken);
                    _offset = Math.Max(_offset, update.GetProperty("update_id").GetInt64() + 1);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException)
            {
                _logger.LogWarning("Telegram polling failed; retrying shortly. {ErrorType}", exception.GetType().Name);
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
                await ShowGroups(configuration, fromId, chatId, cancellationToken);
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

        CallbackAction? action;
        lock (_callbackLock)
        {
            _callbacks.TryGetValue(data, out action);
            _callbacks.Remove(data);
        }
        if (action is null || action.UserId != userId)
        {
            if (!string.IsNullOrEmpty(callbackId))
                await AnswerCallback(configuration.BotToken, callbackId!, string.Empty, cancellationToken);
            return;
        }

        if (!string.IsNullOrEmpty(callbackId))
            await AnswerCallback(configuration.BotToken, callbackId!, string.Empty, cancellationToken);
        var chatIdFromCallback = ReadChatId(callback);
        var messageId = callback.TryGetProperty("message", out var callbackMessage) &&
                        callbackMessage.TryGetProperty("message_id", out var messageIdElement)
            ? messageIdElement.GetInt64()
            : 0;
        await HandleCallback(configuration, action, chatIdFromCallback, messageId, cancellationToken);
    }

    private async Task HandleCallback(TelegramControlConfiguration configuration, CallbackAction callback,
        long chatId, long messageId, CancellationToken cancellationToken)
    {
        switch (callback.Action)
        {
            case "menu":
                await ShowGroups(configuration, callback.UserId, chatId, cancellationToken, messageId);
                return;
            case "group":
                if (callback.Group is not null && CanAccessGroup(configuration, callback.UserId, callback.Group))
                    await ShowGroup(configuration, callback.UserId, chatId, messageId, callback.Group, cancellationToken);
                return;
            case "all":
                if (IsSuperAdmin(configuration, callback.UserId))
                    await ShowGroup(configuration, callback.UserId, chatId, messageId, "*", cancellationToken);
                return;
            case "back":
                await ShowGroups(configuration, callback.UserId, chatId, cancellationToken, messageId);
                return;
            case "refresh":
                if (callback.Group is not null && CanAccessGroup(configuration, callback.UserId, callback.Group))
                    await ShowGroup(configuration, callback.UserId, chatId, messageId, callback.Group, cancellationToken);
                return;
            case "transfer_resource":
                if (callback.Group is not null && CanAccessGroup(configuration, callback.UserId, callback.Group))
                {
                    await BeginTransfer(configuration.BotToken, callback.UserId, chatId, messageId,
                        callback.Group, cancellationToken);
                }
                return;
            case "resource_food":
            case "resource_wood":
            case "resource_steel":
            case "resource_oil":
            case "resource_all":
                if (callback.Group is not null && CanAccessGroup(configuration, callback.UserId, callback.Group))
                    await SelectTransferResource(configuration.BotToken, callback.UserId, chatId, messageId,
                        callback.Group, callback.Action[9..], cancellationToken);
                return;
            case "transfer_confirm":
                await ConfirmTransfer(configuration, callback.UserId, chatId, messageId, cancellationToken);
                return;
            case "transfer_cancel":
                _transfers.Remove(callback.UserId);
                await SendOrEdit(configuration.BotToken, chatId, messageId, "Отправка отменена.",
                    MenuKeyboard(configuration.BotToken, callback.UserId), cancellationToken);
                return;
            default:
                if (callback.Group is not null && CanAccessGroup(configuration, callback.UserId, callback.Group))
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
            rows.Add([Button(configuration.BotToken, userId, "group", group, group)]);
        if (IsSuperAdmin(configuration, userId))
            rows.Add([Button(configuration.BotToken, userId, "all", "*", "Все группы")]);
        if (rows.Count == 0)
        {
            await SendOrEdit(configuration.BotToken, chatId, messageId,
                "Нет назначенных групп аккаунтов.", MenuKeyboard(configuration.BotToken, userId), cancellationToken);
            return;
        }
        await SendOrEdit(configuration.BotToken, chatId, messageId, "Выберите группу аккаунтов:",
            new { inline_keyboard = rows }, cancellationToken);
    }

    private async Task ShowGroup(TelegramControlConfiguration configuration, long userId, long chatId,
        long messageId, string group, CancellationToken cancellationToken)
    {
        var accounts = GetManagedAccounts(group);
        var online = accounts.Count(account => account.Connected);
        var offline = accounts.Count - online;
        var resources = ReadResourceTotals(accounts);
        var groupTitle = group == "*" ? "Все группы" : group;
        var text = $"Группа: {groupTitle}\nАккаунты: {accounts.Count} (онлайн {online}, офлайн {offline})\n" +
                   $"Склад: еда {resources.WarehouseFood:N0}, дерево {resources.WarehouseWood:N0}, " +
                   $"сталь {resources.WarehouseSteel:N0}, нефть {resources.WarehouseOil:N0}\n" +
                   $"Рюкзак: еда {resources.BagFood:N0}, дерево {resources.BagWood:N0}, " +
                   $"сталь {resources.BagSteel:N0}, нефть {resources.BagOil:N0}";
        foreach (var account in accounts.Where(account => account.Connected))
            _backend.TrySend(new { action = "bag_items", account = account.Path });
        await SendOrEdit(configuration.BotToken, chatId, messageId, text,
            GroupKeyboard(configuration.BotToken, userId, group), cancellationToken);
    }

    private object GroupKeyboard(string token, long userId, string group)
    {
        var rows = new List<object[]>();
        rows.Add([
            Button(token, userId, "connect", group, "Подключить все"),
            Button(token, userId, "disconnect", group, "Отключить все")
        ]);
        rows.Add([
            Button(token, userId, "farm_start", group, "Старт Auto Farm"),
            Button(token, userId, "farm_stop", group, "Стоп Auto Farm")
        ]);
        rows.Add([
            Button(token, userId, "grow_start", group, "Старт GrowUP"),
            Button(token, userId, "grow_stop", group, "Стоп GrowUP")
        ]);
        rows.Add([
            Button(token, userId, "training_start", group, "Старт тренировки"),
            Button(token, userId, "training_stop", group, "Стоп тренировки")
        ]);
        rows.Add([
            Button(token, userId, "reconnect_on", group, "Автопереподключение ВКЛ"),
            Button(token, userId, "reconnect_off", group, "Автопереподключение ВЫКЛ")
        ]);
        rows.Add([Button(token, userId, "transfer_resource", group, "Отправить ресурсы")]);
        rows.Add([
            Button(token, userId, "refresh", group, "Обновить"),
            Button(token, userId, "back", group, "Назад к группам")
        ]);
        return new { inline_keyboard = rows };
    }

    private async Task RunGroupAction(TelegramControlConfiguration configuration, CallbackAction callback,
        long chatId, long messageId, CancellationToken cancellationToken)
    {
        var group = callback.Group!;
        var accounts = GetManagedAccounts(group);
        if (accounts.Count == 0)
        {
            await SendOrEdit(configuration.BotToken, chatId, messageId, "В выбранной группе нет аккаунтов.",
                GroupKeyboard(configuration.BotToken, callback.UserId, group), cancellationToken);
            return;
        }

        var accepted = 0;
        var targets = callback.Action switch
        {
            "connect" => accounts.Where(account => !account.Connected).ToList(),
            "disconnect" => accounts.Where(account => account.Connected).ToList(),
            "reconnect_on" or "reconnect_off" => accounts,
            _ => accounts.Where(account => account.Connected).ToList()
        };
        foreach (var account in targets)
        {
            object command;
            switch (callback.Action)
            {
                case "connect":
                    command = new { action = "connect", account = account.Path, capture_path = account.Path,
                        custom_server_host = account.Session.UseCustomServer ? account.Session.CustomServerHost : null };
                    break;
                case "disconnect":
                    command = new { action = "disconnect", account = account.Path };
                    break;
                case "farm_start":
                case "farm_stop":
                case "reconnect_on":
                case "reconnect_off":
                    if (BuildFarmPlanCommand(account.Path, callback.Action) is not { } farmCommand)
                        continue;
                    command = farmCommand;
                    break;
                case "grow_start":
                    command = new { action = "growup_start", account = account.Path, mode = "city",
                        research = false, heroes = false, use_bag_resources = false };
                    break;
                case "grow_stop":
                    command = new { action = "growup_stop", account = account.Path };
                    break;
                case "training_start":
                    command = new { action = "training_start", account = account.Path, count = 0u };
                    break;
                case "training_stop":
                    command = new { action = "training_stop", account = account.Path };
                    break;
                default:
                    return;
            }
            if (_backend.TrySend(command))
                accepted++;
        }

        var message = callback.Action switch
        {
            "connect" => $"Подключение поставлено в очередь для {accepted} аккаунтов.",
            "disconnect" => $"Отключение поставлено в очередь для {accepted} аккаунтов.",
            "farm_start" => $"Запуск Auto Farm принят для {accepted} аккаунтов с сохранённым планом.",
            "farm_stop" => $"Остановка Auto Farm принята для {accepted} аккаунтов.",
            "grow_start" => $"Запуск GrowUP принят для {accepted} аккаунтов.",
            "grow_stop" => $"Остановка GrowUP принята для {accepted} аккаунтов.",
            "training_start" => $"Запуск тренировки принят для {accepted} аккаунтов.",
            "training_stop" => $"Остановка тренировки принята для {accepted} аккаунтов.",
            "reconnect_on" => $"Автопереподключение включено для {accepted} аккаунтов.",
            "reconnect_off" => $"Автопереподключение выключено для {accepted} аккаунтов.",
            _ => "Команда обработана."
        };
        await SendOrEdit(configuration.BotToken, chatId, messageId, message,
            GroupKeyboard(configuration.BotToken, callback.UserId, group), cancellationToken);
    }

    private static object? BuildFarmPlanCommand(string accountPath, string action)
    {
        var settings = new AutoFarmSettings();
        var store = new AutoFarmPlanStore(AutoFarmPlanStore.PathFor(AccountStore.DefaultRegistryPath));
        store.LoadInto(AutoFarmPlanStore.KeyFor(accountPath), settings);
        var enable = action == "farm_start";
        if (action is "farm_start" or "farm_stop")
            settings.Enabled = enable;
        if (action is "reconnect_on" or "reconnect_off")
            settings.AutoDisconnectNextFarm = action == "reconnect_on";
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
        rows.Add([Button(token, userId, "resource_food", group, "Еда"), Button(token, userId, "resource_wood", group, "Дерево")]);
        rows.Add([Button(token, userId, "resource_steel", group, "Сталь"), Button(token, userId, "resource_oil", group, "Нефть")]);
        rows.Add([Button(token, userId, "resource_all", group, "Все ресурсы")]);
        rows.Add([Button(token, userId, "transfer_cancel", group, "Отмена"), Button(token, userId, "back", group, "Назад")]);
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
            $"Выбран ресурс: {ResourceLabel(resource)}. Отправьте количество в миллионах (целое число):",
            TransferCancelKeyboard(token, userId, group), cancellationToken);
    }

    private async Task HandleTransferInput(TelegramControlConfiguration configuration, long userId,
        long chatId, string text, CancellationToken cancellationToken)
    {
        if (!_transfers.TryGetValue(userId, out var transfer) || !CanAccessGroup(configuration, userId, transfer.Group))
            return;
        if (transfer.Resource.Length == 0)
            return;
        if (transfer.Millions == 0)
        {
            if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount == 0 ||
                amount > ulong.MaxValue / 1_000_000UL)
            {
                await SendText(configuration.BotToken, chatId, "Введите целое количество миллионов больше нуля.",
                    TransferCancelKeyboard(configuration.BotToken, userId, transfer.Group), cancellationToken);
                return;
            }
            transfer.Millions = amount;
            await SendText(configuration.BotToken, chatId, "Введите ID игрока-получателя:",
                TransferCancelKeyboard(configuration.BotToken, userId, transfer.Group), cancellationToken);
            return;
        }
        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var targetId) || targetId == 0)
        {
            await SendText(configuration.BotToken, chatId, "ID получателя должен быть положительным числом.",
                TransferCancelKeyboard(configuration.BotToken, userId, transfer.Group), cancellationToken);
            return;
        }

        transfer.TargetId = targetId;
        var row = new object[]
        {
            Button(configuration.BotToken, userId, "transfer_confirm", transfer.Group, "Подтвердить отправку"),
            Button(configuration.BotToken, userId, "transfer_cancel", transfer.Group, "Отмена")
        };
        await SendText(configuration.BotToken, chatId,
            $"Подтвердите: {ResourceLabel(transfer.Resource)} — {transfer.Millions:N0} млн. получателю {transfer.TargetId:N0}, группа «{transfer.Group}».",
            new { inline_keyboard = new[] { row } }, cancellationToken);
    }

    private async Task ConfirmTransfer(TelegramControlConfiguration configuration, long userId,
        long chatId, long messageId, CancellationToken cancellationToken)
    {
        if (!_transfers.Remove(userId, out var transfer) || !CanAccessGroup(configuration, userId, transfer.Group))
            return;
        var accounts = GetManagedAccounts(transfer.Group)
            .Where(account => account.Connected)
            .Select(account => account.Path)
            .ToArray();
        if (accounts.Length == 0)
        {
            await SendOrEdit(configuration.BotToken, chatId, messageId,
                "Нет подключённых аккаунтов в выбранной группе.", MenuKeyboard(configuration.BotToken, userId), cancellationToken);
            return;
        }

        var command = new
        {
            action = "transport_bulk_start",
            accounts,
            target_id = transfer.TargetId,
            food_millions = transfer.Resource is "food" or "all" ? transfer.Millions : 0UL,
            wood_millions = transfer.Resource is "wood" or "all" ? transfer.Millions : 0UL,
            steel_millions = transfer.Resource is "steel" or "all" ? transfer.Millions : 0UL,
            oil_millions = transfer.Resource is "oil" or "all" ? transfer.Millions : 0UL,
            use_bag_resources = true
        };
        var subscription = _events.Subscribe();
        if (!_backend.TrySend(command))
        {
            subscription.Dispose();
            await SendOrEdit(configuration.BotToken, chatId, messageId,
                "Не удалось запустить массовую отправку: локальный BackendService недоступен.",
                MenuKeyboard(configuration.BotToken, userId), cancellationToken);
            return;
        }
        await SendOrEdit(configuration.BotToken, chatId, messageId,
            $"Массовая отправка запущена для {accounts.Length} аккаунтов. Сообщу результат по завершении.",
            MenuKeyboard(configuration.BotToken, userId), cancellationToken);
        _ = NotifyBulkCompletion(configuration.BotToken, chatId, transfer.TargetId, subscription, cancellationToken);
    }

    private async Task NotifyBulkCompletion(string token, long chatId, ulong targetId,
        EventSubscription subscription, CancellationToken cancellationToken)
    {
        ulong food = 0, wood = 0, steel = 0, oil = 0;
        try
        {
            while (await subscription.Reader.WaitToReadAsync(cancellationToken))
            {
                while (subscription.Reader.TryRead(out var line))
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (!root.TryGetProperty("type", out var type) || type.GetString() != "transport_bulk_state" ||
                        !root.TryGetProperty("state", out var state))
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
                        await SendText(token, chatId,
                            $"Массовая отправка завершена. Обработано аккаунтов: {count}. Получатель: {targetId:N0}.\n" +
                            $"Доставлено: еда {food:N0}, дерево {wood:N0}, сталь {steel:N0}, нефть {oil:N0}.",
                            null, cancellationToken);
                        return;
                    }
                    if (stateName is "no_accounts" or "stopped")
                    {
                        await SendText(token, chatId,
                            "Массовая отправка не выполнена: нет подключённых аккаунтов или операция остановлена.",
                            null, cancellationToken);
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is JsonException or HttpRequestException or IOException)
        {
            _logger.LogWarning("Could not notify Telegram chat about bulk transport completion. {ErrorType}", exception.GetType().Name);
        }
        finally
        {
            subscription.Dispose();
        }
    }

    private object TransferCancelKeyboard(string token, long userId, string group) => new
    {
        inline_keyboard = new[]
        {
            new[] { Button(token, userId, "transfer_cancel", group, "Отмена") }
        }
    };

    private object MenuKeyboard(string token, long userId) => new
    {
        inline_keyboard = new[]
        {
            new[] { Button(token, userId, "menu", null, "Меню") }
        }
    };

    private object Button(string token, long userId, string action, string? group, string label)
    {
        string callbackData;
        lock (_callbackLock)
        {
            if (_callbacks.Count > 10_000)
                _callbacks.Clear();
            var key = Guid.NewGuid().ToString("N")[..12];
            callbackData = "c:" + key;
            _callbacks[callbackData] = new CallbackAction(userId, action, group);
        }
        return new { text = label, callback_data = callbackData };
    }

    private async Task AnswerCallback(string token, string callbackId, string text, CancellationToken cancellationToken)
    {
        await TelegramPost(token, "answerCallbackQuery", new { callback_query_id = callbackId, text }, cancellationToken);
    }

    private async Task SendText(string token, long chatId, string text, object? keyboard, CancellationToken cancellationToken)
    {
        var payload = new { chat_id = chatId, text, reply_markup = keyboard };
        await TelegramPost(token, "sendMessage", payload, cancellationToken);
    }

    private async Task SendOrEdit(string token, long chatId, long messageId, string text,
        object keyboard, CancellationToken cancellationToken)
    {
        if (messageId <= 0)
        {
            await SendText(token, chatId, text, keyboard, cancellationToken);
            return;
        }
        await TelegramPost(token, "editMessageText", new
        {
            chat_id = chatId,
            message_id = messageId,
            text,
            reply_markup = keyboard
        }, cancellationToken);
    }

    private async Task TelegramPost(string token, string method, object payload, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(BotUri(token, method), payload, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Telegram {method} returned HTTP {(int)response.StatusCode}.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        if (!document.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            throw new HttpRequestException($"Telegram {method} returned an unsuccessful response.");
    }

    private static Uri BotUri(string token, string method) =>
        new($"https://api.telegram.org/bot{token}/{method}");

    private bool IsAuthorized(TelegramControlConfiguration configuration, long userId) =>
        IsSuperAdmin(configuration, userId) || configuration.GroupManagerIds.Values.Any(ids => ids.Contains(userId));

    private static bool IsSuperAdmin(TelegramControlConfiguration configuration, long userId) =>
        configuration.SuperAdminIds.Contains(userId);

    private static bool CanAccessGroup(TelegramControlConfiguration configuration, long userId, string group) =>
        group == "*"
            ? IsSuperAdmin(configuration, userId)
            : IsSuperAdmin(configuration, userId) ||
              (configuration.GroupManagerIds.TryGetValue(group, out var ids) && ids.Contains(userId));

    private IReadOnlyList<string> AvailableGroups(TelegramControlConfiguration configuration, long userId)
    {
        if (IsSuperAdmin(configuration, userId))
            return GetManagedAccounts("*").Select(account => account.Session.AccountGroup)
                .Where(group => !string.IsNullOrWhiteSpace(group))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(group => group, StringComparer.OrdinalIgnoreCase).ToArray();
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
            if (group != "*" && !string.Equals(session.AccountGroup, group, StringComparison.OrdinalIgnoreCase))
                continue;
            result.Add(new ManagedAccount(path, session, _backend.IsConnected(path)));
        }
        return result;
    }

    private (ulong WarehouseFood, ulong WarehouseWood, ulong WarehouseSteel, ulong WarehouseOil,
        ulong BagFood, ulong BagWood, ulong BagSteel, ulong BagOil) ReadResourceTotals(IReadOnlyList<ManagedAccount> accounts)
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
                if (!root.TryGetProperty("account", out var accountElement) || accountElement.ValueKind != JsonValueKind.String)
                    continue;
                var accountPath = accountElement.GetString() ?? string.Empty;
                if (!names.Contains(accountPath) || !root.TryGetProperty("known", out var known) ||
                    known.ValueKind != JsonValueKind.True)
                    continue;
                var eventType = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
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
                        if (!item.TryGetProperty("id", out var itemId) || !item.TryGetUInt32(out var parsedId) ||
                            !item.TryGetProperty("count", out var countElement) || !countElement.TryGetUInt64(out var count))
                            continue;
                        var definition = ItemCatalog.Find(parsedId);
                        if (definition?.Resource is not { } resource)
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
        return (warehouseFood, warehouseWood, warehouseSteel, warehouseOil, bagFood, bagWood, bagSteel, bagOil);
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

    private static string ResourceLabel(string resource) => resource switch
    {
        "food" => "еда",
        "wood" => "дерево",
        "steel" => "сталь",
        "oil" => "нефть",
        "all" => "все ресурсы",
        _ => resource
    };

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
