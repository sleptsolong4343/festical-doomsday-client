using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using FesticalDoomsday.Client.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FesticalDoomsday.Client.Services;

public sealed class TelegramControlBotService : BackgroundService
{
    private sealed record CallbackAction(long UserId, string Action, string? Group);
    private sealed record QueuedUpdate(string BotToken, long UpdateId, JsonElement Update);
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
    private sealed class UploadState
    {
        public List<string> Paths { get; } = [];
        public HashSet<string> AssignedIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public long CounterMessageId { get; set; }
        public bool AwaitingName { get; set; }
    }
    private sealed record PendingDelete(string Group, string Path, string Name);
    private sealed record PendingGroupDelete(string Group, IReadOnlyList<string> Paths);
    private sealed record PendingRotationInput(string Group, RotationParameter Parameter);
    private enum RotationParameter { Batch, Minutes }
    private sealed record ResourceSnapshot(ulong Food, ulong Wood, ulong Steel, ulong Oil, DateTimeOffset UpdatedAt);
    private const int MaxDetailAccounts = 40;
    private const int MaxErrorReplyLength = 500;
    private const int MaxGroupNameLength = 40;
    private const long MaxUploadBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan BagRefreshTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BagRefreshPoll = TimeSpan.FromMilliseconds(100);
    private const string FarmResourcePrefix = "farm_res_";
    private const string DeletePickPrefix = "delete_pick_";
    private const string RotationBatchPrefix = "rotation_batch_";
    private const string RotationMinutesPrefix = "rotation_minutes_";
    private static readonly int[] RotationBatchPresets = [1, 2, 3, 5, 10, 15];
    private static readonly int[] RotationMinutePresets = [2, 3, 4, 5, 10, 15];

    private readonly TelegramControlSettingsStore _settings;
    private readonly AccountStore _accounts;
    private readonly ITelegramControlBackend _backend;
    private readonly EventHub _events;
    private readonly ILogger<TelegramControlBotService> _logger;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(35) };
    private readonly ConcurrentDictionary<long, TransferState> _transfers = new();
    private readonly ConcurrentDictionary<long, string> _selectedGroups = new();
    private readonly ConcurrentDictionary<long, UploadState> _uploads = new();
    private readonly ConcurrentDictionary<long, PendingDelete> _pendingDeletes = new();
    private readonly ConcurrentDictionary<long, PendingGroupDelete> _pendingGroupDeletes = new();
    private readonly ConcurrentDictionary<long, PendingRotationInput> _pendingRotationInputs = new();
    private readonly GrowUpRotationService _rotation;
    private readonly ConcurrentDictionary<string, ResourceSnapshot> _warehouseByAccount = new(PathComparer());
    private readonly ConcurrentDictionary<string, ResourceSnapshot> _bagByAccount = new(PathComparer());
    private long _offset;

    public TelegramControlBotService(
        TelegramControlSettingsStore settings,
        AccountStore accounts,
        ITelegramControlBackend backend,
        EventHub events,
        GrowUpRotationService rotation,
        ILogger<TelegramControlBotService> logger)
    {
        _settings = settings;
        _accounts = accounts;
        _backend = backend;
        _events = events;
        _rotation = rotation;
        _logger = logger;
        _backend.AccountConnected += OnAccountConnected;
    }

    internal TelegramControlBotService(
        TelegramControlSettingsStore settings,
        AccountStore accounts,
        ITelegramControlBackend backend,
        EventHub events,
        GrowUpRotationService rotation,
        ILogger<TelegramControlBotService> logger,
        HttpMessageHandler handler)
        : this(settings, accounts, backend, events, rotation, logger)
    {
        _http.Dispose();
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(35) };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _ = ConsumeResourceEventsAsync(stoppingToken);
        // Actions over a whole group can take longer than Telegram waits for a button answer, so polling
        // answers buttons at once while a single worker applies the updates in order.
        var queue = Channel.CreateUnbounded<QueuedUpdate>();
        var worker = Task.Run(() => ProcessUpdates(queue.Reader, stoppingToken), CancellationToken.None);
        try
        {
            await PollUpdates(queue.Writer, stoppingToken);
        }
        finally
        {
            queue.Writer.TryComplete();
            await worker;
        }
    }

    private async Task PollUpdates(ChannelWriter<QueuedUpdate> queue, CancellationToken stoppingToken)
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
                if (!string.Equals(_settings.Current.BotToken, configuration.BotToken, StringComparison.Ordinal))
                {
                    _offset = 0;
                    continue;
                }
                foreach (var update in updates)
                {
                    if (!update.TryGetProperty("update_id", out var updateIdElement) || !updateIdElement.TryGetInt64(out var updateId))
                        continue;
                    if (update.TryGetProperty("callback_query", out var callback) &&
                        callback.TryGetProperty("id", out var idElement) &&
                        idElement.GetString() is { Length: > 0 } callbackId)
                        await AnswerCallback(configuration.BotToken, callbackId, string.Empty, stoppingToken);
                    queue.TryWrite(new QueuedUpdate(configuration.BotToken, updateId, update));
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

    private async Task ProcessUpdates(ChannelReader<QueuedUpdate> queue, CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var queued in queue.ReadAllAsync(stoppingToken))
            {
                var configuration = _settings.Current;
                if (!string.Equals(configuration.BotToken, queued.BotToken, StringComparison.Ordinal))
                    continue;
                try
                {
                    await HandleUpdate(configuration, queued.Update, stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    ReportError($"update {queued.UpdateId}", exception);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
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
            if (message.TryGetProperty("document", out var document))
            {
                await HandleUploadDocument(configuration, fromId, chatId, document, cancellationToken);
                return;
            }
            var text = message.TryGetProperty("text", out var textElement) ? textElement.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(text))
                return;
            if (text.StartsWith('/'))
            {
                _pendingRotationInputs.TryRemove(fromId, out _);
                await OpenMenu(configuration, fromId, chatId, cancellationToken);
                return;
            }
            if (_uploads.TryGetValue(fromId, out var upload) && upload.AwaitingName)
            {
                await FinishUploadWithNewGroup(configuration, fromId, chatId, text, cancellationToken);
                return;
            }
            if (_pendingRotationInputs.TryGetValue(fromId, out var pendingRotation))
            {
                await HandleRotationInput(configuration, fromId, chatId, pendingRotation, text, cancellationToken);
                return;
            }
            await HandleTransferInput(configuration, fromId, chatId, text, cancellationToken);
            return;
        }

        if (!update.TryGetProperty("callback_query", out var callback))
            return;
        var callbackChatId = ReadCallbackChatId(callback);
        var userId = ReadUserId(callback, "from");
        var data = callback.TryGetProperty("data", out var dataElement) ? dataElement.GetString() : null;
        if (userId <= 0 || string.IsNullOrEmpty(data) || !IsAuthorized(configuration, userId))
            return;
        // Callback updates carry the chat inside the message; private chats use the user ID as chat ID.
        if (callbackChatId == 0)
            callbackChatId = userId;

        // Callback data is stateless (action plus group token), so buttons keep working after a client restart.
        var separator = data.IndexOf(':');
        var action = separator < 0 ? data : data[..separator];
        var groupToken = separator < 0 ? null : data[(separator + 1)..];
        var group = groupToken is null ? null : ResolveGroup(configuration, userId, groupToken);
        if (groupToken is not null && group is null)
        {
            await SendText(configuration.BotToken, callbackChatId,
                "Кнопка устарела или группа недоступна. Откройте меню командой /start.", MenuKeyboard(), cancellationToken);
            return;
        }

        // Any button press cancels a number the user was about to type.
        _pendingRotationInputs.TryRemove(userId, out _);
        var messageId = callback.TryGetProperty("message", out var callbackMessage) &&
                        callbackMessage.TryGetProperty("message_id", out var messageIdElement)
            ? messageIdElement.GetInt64()
            : 0;
        try
        {
            await HandleCallback(configuration, new CallbackAction(userId, action, group), callbackChatId, messageId,
                cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The user gets the reason and the menu keyboard back instead of a dead button.
            ReportError($"callback '{action}'", exception);
            var reason = exception.Message.Replace(configuration.BotToken, "***", StringComparison.Ordinal);
            if (reason.Length > MaxErrorReplyLength)
                reason = reason[..MaxErrorReplyLength] + "…";
            await SendText(configuration.BotToken, callbackChatId,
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
            case "upload_choose":
                await ShowUploadGroups(configuration, callback.UserId, chatId, cancellationToken);
                return;
            case "upload_new":
                await BeginNewGroupUpload(configuration, callback.UserId, chatId, cancellationToken);
                return;
            case "upload_cancel":
                await CancelUpload(configuration.BotToken, callback.UserId, chatId, messageId, cancellationToken);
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
            case "rotation_menu":
                await ShowRotationMenu(configuration.BotToken, callback.UserId, chatId, messageId, callback.Group,
                    null, cancellationToken);
                return;
            case "rotation_batch_custom":
                await BeginRotationInput(configuration.BotToken, callback.UserId, chatId, callback.Group,
                    RotationParameter.Batch, cancellationToken);
                return;
            case "rotation_minutes_custom":
                await BeginRotationInput(configuration.BotToken, callback.UserId, chatId, callback.Group,
                    RotationParameter.Minutes, cancellationToken);
                return;
            case "add_accounts":
                await BeginUpload(configuration, callback.UserId, chatId, cancellationToken);
                return;
            case "upload_to":
                await SaveUploadsToGroup(configuration, callback.UserId, chatId, messageId, callback.Group, cancellationToken);
                return;
            case "delete_menu":
                await ShowDeleteMenu(configuration.BotToken, callback.UserId, chatId, messageId, callback.Group,
                    cancellationToken);
                return;
            case "delete_yes":
                await ConfirmDelete(configuration, callback.UserId, chatId, messageId, callback.Group, cancellationToken);
                return;
            case "delete_group":
                await ShowDeleteGroup(configuration.BotToken, callback.UserId, chatId, messageId, callback.Group,
                    cancellationToken);
                return;
            case "delete_group_yes":
                await ConfirmDeleteGroup(configuration, callback.UserId, chatId, messageId, callback.Group,
                    cancellationToken);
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
                if (callback.Action.StartsWith(DeletePickPrefix, StringComparison.Ordinal))
                    await PickDelete(configuration, callback.UserId, chatId, messageId, callback.Group, callback.Action,
                        cancellationToken);
                else if (TryParseRotationPreset(callback.Action, out var rotationParameter, out var rotationValue))
                    await SaveRotationValue(configuration, callback.UserId, chatId, messageId, callback.Group,
                        rotationParameter, rotationValue, cancellationToken);
                else
                    await RunGroupAction(configuration, callback, chatId, messageId, cancellationToken);
                return;
        }
    }

    private async Task ShowGroups(TelegramControlConfiguration configuration, long userId, long chatId,
        CancellationToken cancellationToken, long messageId = 0, string? notice = null)
    {
        var prefix = notice is null ? string.Empty : notice + "\n\n";
        var groups = AvailableGroups(configuration, userId);
        var rows = new List<object[]>();
        foreach (var group in groups)
            rows.Add([Button("group", group, GroupTitle(group))]);
        if (IsSuperAdmin(configuration, userId))
            rows.Add([Button("group", "*", "Все группы")]);
        if (rows.Count == 0)
        {
            await SendOrEdit(configuration.BotToken, chatId, messageId,
                prefix + "Нет назначенных групп аккаунтов.", MenuKeyboard(), cancellationToken);
            return;
        }
        await SendOrEdit(configuration.BotToken, chatId, messageId, prefix + "Выберите группу аккаунтов:",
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
        RememberGroup(userId, group);
        var accounts = GetManagedAccounts(group);
        var plans = accounts.Select(account => LoadFarmSettings(account.Path)).ToList();
        var total = accounts.Count;
        var connected = accounts.Count(account => account.Connected);
        var reconnect = plans.Count(plan => plan.AutoDisconnectNextFarm);
        var growUp = CountEnabledStates(accounts, "growup_state");
        var training = CountEnabledStates(accounts, "auto_train_state");
        var resources = await ReadFreshResourceTotals(accounts, cancellationToken);
        var rotation = _rotation.Status;
        // The awake rotation batch runs GrowUP and training before any state event has arrived.
        var batchAwake = rotation.Enabled ? rotation.ActiveAccounts : 0;
        var rotationSettings = _settings.Current;
        var rotationText = rotation.Enabled
            ? $"🟢 ВКЛ (пачка {rotation.BatchSize} акк. / {rotation.Minutes} мин.)"
            : $"🔴 ВЫКЛ (настроено: {rotationSettings.RotationBatchSize} акк. / {rotationSettings.RotationBatchMinutes} мин.)";
        var summary = new List<string>
        {
            $"Группа: {GroupTitle(group)}",
            $"Аккаунтов: {total}",
            $"Подключено: {connected}/{total} | Автопереподключение: {reconnect}/{total}",
            $"Автофарм: {FarmSummary(plans, total)}",
            $"Авто-тренировка: {ModuleSummary(Math.Max(training, batchAwake), total)}",
            $"GrowUP (стройка): {ModuleSummary(Math.Max(growUp, batchAwake), total)}",
            $"Исследования: {FlagSummary(accounts.Count(account => account.Session.GrowUpResearchTarget), total)}",
            $"Опыт героев: {FlagSummary(accounts.Count(account => account.Session.GrowUpHeroesTarget), total)}",
            $"Авто-сбор наград и почты: {(AppLog.GiftCollectEnabled ? "🟢 ВКЛ" : "🔴 ВЫКЛ")}",
            $"Помощь альянсу: {HelpSummary(accounts, total)}",
            $"Ротация: {rotationText}",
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
        rows.Add([Button("farm_res_random", group, "🎲 Рандом (все разные)")]);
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
        rows.Add([Button("growup_on", group, "🏗 GrowUP ВКЛ"), Button("growup_off", group, "⏹ GrowUP ВЫКЛ")]);
        rows.Add([Button("rotation_on", group, "🔁 Стройка + Тренировка ВКЛ"), Button("rotation_off", group, "⏹ Ротация ВЫКЛ")]);
        rows.Add([Button("rotation_menu", group, "⚙️ Настройка ротации")]);
        rows.Add([Button("training_on", group, "⚔️ Тренировка ВКЛ"), Button("training_off", group, "⏹ Тренировка ВЫКЛ")]);
        rows.Add([Button("research_on", group, "🔬 Исследования ВКЛ"), Button("research_off", group, "⏹ Исследования ВЫКЛ")]);
        rows.Add([Button("heroes_on", group, "🦸 Герои ВКЛ"), Button("heroes_off", group, "⏹ Герои ВЫКЛ")]);
        rows.Add([Button("rewards_on", group, "🎁 Сбор наград ВКЛ"), Button("rewards_off", group, "⏹ Сбор наград ВЫКЛ")]);
        rows.Add([Button("add_accounts", group, "➕ Добавить аккаунты"), Button("delete_menu", group, "🗑 Удалить аккаунт")]);
        if (group != TelegramGroupCatalog.AllAccountsKey)
            rows.Add([Button("delete_group", group, "🗑 Удалить всю группу")]);
        rows.Add([Button("connect", group, "🔌 Подключить"), Button("disconnect", group, "⏻ Отключить")]);
        rows.Add([Button("reconnect_toggle", group, "🔄 Вкл/выкл автопереподключение")]);
        rows.Add([Button("help_fast", group, "🤝 Помощь: быстро"), Button("help_human", group, "👤 Помощь: человек"), Button("help_off", group, "🚫 Помощь ВЫКЛ")]);
        rows.Add([Button("groups", null, "↩️ Выбрать группу")]);
        return new { inline_keyboard = rows };
    }

    private async Task<ResourceTotals> ReadFreshResourceTotals(IReadOnlyList<ManagedAccount> accounts,
        CancellationToken cancellationToken)
    {
        // Bag replies arrive asynchronously; wait until every requested account has answered, or the timeout passes.
        var requestedAt = DateTimeOffset.UtcNow;
        var requested = new List<string>();
        foreach (var account in accounts.Where(item => item.Connected))
        {
            if (_backend.TrySend(new { action = "bag_items", account = account.Path }))
                requested.Add(account.Path);
        }
        var deadline = requestedAt + BagRefreshTimeout;
        while (DateTimeOffset.UtcNow < deadline &&
               requested.Any(path => !_bagByAccount.TryGetValue(path, out var bag) || bag.UpdatedAt < requestedAt))
        {
            await Task.Delay(BagRefreshPoll, cancellationToken);
        }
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

        if (action == "rotation_on")
        {
            // A null scope means every account, so the "*" group also covers accounts added later.
            var scope = group == TelegramGroupCatalog.AllAccountsKey
                ? null
                : accounts.Select(account => account.Path).ToList();
            var settings = _settings.Current;
            _rotation.Start(scope, settings.RotationBatchSize, settings.RotationBatchMinutes);
            await ShowMainMenu(configuration.BotToken, callback.UserId, chatId, messageId, group,
                $"✅ Ротация «Стройка + Тренировка» включена: пачка {settings.RotationBatchSize} акк., интервал {settings.RotationBatchMinutes} мин.", cancellationToken);
            return;
        }
        if (action == "rotation_off")
        {
            // The rotation is one global service, so turning it off stops the accounts it started in any group.
            var stopped = _rotation.Stop();
            await ShowMainMenu(configuration.BotToken, callback.UserId, chatId, messageId, group,
                $"✅ Ротация выключена, GrowUP и тренировка остановлены на {stopped} аккаунтах.", cancellationToken);
            return;
        }

        if (action is "help_fast" or "help_human" or "help_off")
        {
            var mode = action switch
            {
                "help_fast" => "fast",
                "help_human" => "human",
                _ => "disabled"
            };
            var applied = 0;
            foreach (var account in accounts)
            {
                // The saved mode is what a later connect applies, so it is stored for offline accounts too.
                account.Session.AllianceHelpMode = mode;
                if (account.Connected && SendAllianceHelp(account.Path, mode))
                    applied++;
            }
            await ShowMainMenu(configuration.BotToken, callback.UserId, chatId, messageId, group,
                $"✅ {HelpNotice(mode, accounts.Count, applied)}", cancellationToken);
            return;
        }

        if (action is "research_on" or "research_off" or "heroes_on" or "heroes_off")
        {
            var enabled = action.EndsWith("_on", StringComparison.Ordinal);
            var research = action.StartsWith("research", StringComparison.Ordinal);
            var applied = 0;
            foreach (var account in accounts)
            {
                if (research)
                    account.Session.GrowUpResearchTarget = enabled;
                else
                    account.Session.GrowUpHeroesTarget = enabled;
                if (account.Connected && _backend.TrySend(GrowUpTargetsCommand(account)))
                    applied++;
            }
            var label = research ? "Исследования" : "Опыт героев";
            await ShowMainMenu(configuration.BotToken, callback.UserId, chatId, messageId, group,
                $"✅ {label} {(enabled ? "ВКЛ" : "ВЫКЛ")} сохранено для {accounts.Count} аккаунтов " +
                $"(подключённых обновлено: {applied}). Действует, пока работает GrowUP.", cancellationToken);
            return;
        }

        if (action is "rewards_on" or "rewards_off")
        {
            // gift_collect_set is one global flag, so the group does not change what it applies to.
            var enabled = action == "rewards_on";
            var state = enabled ? "ВКЛ" : "ВЫКЛ";
            var sent = _backend.TrySend(new { action = "gift_collect_set", enabled });
            var message = sent
                ? $"✅ Авто-сбор наград {state} (общий для всех групп)."
                : $"⚠️ Авто-сбор наград {state} не применён: бэкенд недоступен.";
            await ShowMainMenu(configuration.BotToken, callback.UserId, chatId, messageId, group, message,
                cancellationToken);
            return;
        }

        var targets = action switch
        {
            "connect" => accounts.Where(account => !account.Connected).ToList(),
            "growup_on" or "growup_off" or "training_on" or "training_off" =>
                accounts.Where(account => account.Connected).ToList(),
            _ => accounts
        };
        // Farm and reconnect settings are saved for offline accounts too, so they apply on the next connect.
        var planOnly = action is "farm_start" or "farm_stop" or "reconnect_on" or "reconnect_off"
            || action.StartsWith(FarmResourcePrefix, StringComparison.Ordinal);
        var accepted = 0;
        foreach (var account in targets)
        {
            object? command;
            try
            {
                command = BuildAccountCommand(account, action, accounts.IndexOf(account));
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
            {
                accepted++;
                // growup_targets is ignored until GrowUP runs, so the research/heroes choice follows growup_start.
                if (action == "growup_on")
                    _backend.TrySend(GrowUpTargetsCommand(account));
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
            "growup_on" => $"GrowUP запущен для {accepted} подключённых аккаунтов.",
            "growup_off" => $"GrowUP остановлен для {accepted} подключённых аккаунтов.",
            "training_on" => $"Авто-тренировка запущена для {accepted} подключённых аккаунтов.",
            "training_off" => $"Авто-тренировка остановлена для {accepted} подключённых аккаунтов.",
            _ when action.StartsWith(FarmResourcePrefix, StringComparison.Ordinal) =>
                $"Ресурс фарма «{ResourceLabel(action[FarmResourcePrefix.Length..])}» применён к {accepted} аккаунтам.",
            _ => "Команда обработана."
        };
        if (action == "growup_off" && _rotation.IsEnabled)
            notice += " Ротация GrowUP включена и может запустить GrowUP снова.";
        await ShowMainMenu(configuration.BotToken, callback.UserId, chatId, messageId, group, $"✅ {notice}",
            cancellationToken);
    }

    private static object? BuildAccountCommand(ManagedAccount account, string action, int accountIndex)
    {
        if (action.StartsWith(FarmResourcePrefix, StringComparison.Ordinal))
            return BuildFarmPlanCommand(account.Path, action, accountIndex);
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
                return BuildFarmPlanCommand(account.Path, action, accountIndex);
            case "growup_on":
                return GrowUpRotationService.StartCommand(account.Path);
            case "growup_off":
                return GrowUpRotationService.StopCommand(account.Path);
            case "training_on":
                return new { action = "training_start", account = account.Path, count = 0 };
            case "training_off":
                return new { action = "training_stop", account = account.Path, count = 0 };
            default:
                return null;
        }
    }

    private static object BuildFarmPlanCommand(string accountPath, string action, int accountIndex)
    {
        var settings = LoadFarmSettings(accountPath);
        var enable = action == "farm_start";
        if (action is "farm_start" or "farm_stop")
            settings.Enabled = enable;
        if (action is "reconnect_on" or "reconnect_off")
            settings.AutoDisconnectNextFarm = action == "reconnect_on";
        if (action.StartsWith(FarmResourcePrefix, StringComparison.Ordinal))
            ApplyFarmResource(settings, action[FarmResourcePrefix.Length..], accountIndex);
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
                ["random_resource"] = slot.RandomResource,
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

    /// <summary>Farm start/stop command for one account, used by the headless host.</summary>
    public static object BuildFarmToggleCommand(string accountPath, bool enable) =>
        BuildFarmPlanCommand(accountPath, enable ? "farm_start" : "farm_stop", 0);

    private async Task BeginUpload(TelegramControlConfiguration configuration, long userId, long chatId,
        CancellationToken cancellationToken)
    {
        if (_uploads.TryRemove(userId, out var previous))
            DeleteUnsaved(previous);
        var upload = new UploadState();
        // Device ids are seeded from every account so uploaded accounts never share one with the existing ones.
        foreach (var assigned in AccountStore.CollectAssignedDeviceIds(
                     GetManagedAccounts(TelegramGroupCatalog.AllAccountsKey).Select(account => account.Session)))
            upload.AssignedIds.Add(assigned);
        _uploads[userId] = upload;
        await UpdateUploadCounter(configuration.BotToken, chatId, upload, cancellationToken);
    }

    private async Task HandleUploadDocument(TelegramControlConfiguration configuration, long userId, long chatId,
        JsonElement document, CancellationToken cancellationToken)
    {
        var token = configuration.BotToken;
        if (!_uploads.TryGetValue(userId, out var upload) || upload.AwaitingName)
        {
            await SendText(token, chatId,
                "Чтобы добавить аккаунты, нажмите «➕ Добавить аккаунты» в меню группы и затем отправьте .json файлы.",
                MenuKeyboard(), cancellationToken);
            return;
        }

        var fileName = document.TryGetProperty("file_name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString() ?? string.Empty
            : string.Empty;
        var fileId = document.TryGetProperty("file_id", out var idElement) ? idElement.GetString() : null;
        var fileSize = document.TryGetProperty("file_size", out var sizeElement) && sizeElement.TryGetInt64(out var size)
            ? size
            : 0;
        if (string.IsNullOrEmpty(fileId) || !fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            await SendText(token, chatId, $"⚠️ Файл «{fileName}» пропущен: нужен .json файл аккаунта.",
                UploadKeyboard(), cancellationToken);
            return;
        }
        if (fileSize > MaxUploadBytes)
        {
            await SendText(token, chatId, $"⚠️ Файл «{fileName}» пропущен: он больше {MaxUploadBytes / (1024 * 1024)} МБ.",
                UploadKeyboard(), cancellationToken);
            return;
        }

        string? stagedPath = null;
        try
        {
            var file = await TelegramPost(token, "getFile", new { file_id = fileId }, cancellationToken);
            var filePath = file.TryGetProperty("file_path", out var pathElement) ? pathElement.GetString() : null;
            if (string.IsNullOrEmpty(filePath))
                throw new InvalidDataException("Telegram did not return a file path.");
            using var download = await _http.GetAsync(
                new Uri($"https://api.telegram.org/file/bot{token}/{filePath}"), cancellationToken);
            if (!download.IsSuccessStatusCode)
                throw new HttpRequestException($"Telegram file download returned HTTP {(int)download.StatusCode}.");
            var bytes = await download.Content.ReadAsByteArrayAsync(cancellationToken);
            if (bytes.Length == 0 || bytes.Length > MaxUploadBytes)
                throw new InvalidDataException("the file is empty or too large.");

            Directory.CreateDirectory(AccountStore.DefaultAccountsDirectory);
            var uniqueSuffix = Guid.NewGuid().ToString("N")[..8];
            stagedPath = Path.Combine(AccountStore.DefaultAccountsDirectory,
                $"{SafeFileStem(fileName)}_{uniqueSuffix}.json");
            await File.WriteAllBytesAsync(stagedPath, bytes, cancellationToken);
            AccountStore.Validate(stagedPath);
            var deviceId = AccountStore.AssignRandomDeviceId(stagedPath, upload.AssignedIds);
            upload.AssignedIds.Add(deviceId);
            // The user may have cancelled while the file was downloading; the staged file must not outlive that.
            if (!_uploads.TryGetValue(userId, out var current) || !ReferenceEquals(current, upload))
                throw new InvalidOperationException("the upload was cancelled while the file was downloading.");
            upload.Paths.Add(stagedPath);
            stagedPath = null;
        }
        catch (Exception exception)
        {
            if (stagedPath is not null)
                DeleteStagedFile(stagedPath);
            if (cancellationToken.IsCancellationRequested)
                throw;
            ReportError($"upload of '{fileName}'", exception);
            var reason = Redact(exception.Message, token);
            if (reason.Length > MaxErrorReplyLength)
                reason = reason[..MaxErrorReplyLength] + "…";
            await SendText(token, chatId, $"⚠️ Файл «{fileName}» не принят: {reason}", UploadKeyboard(), cancellationToken);
            return;
        }

        await UpdateUploadCounter(token, chatId, upload, cancellationToken);
    }

    private async Task UpdateUploadCounter(string token, long chatId, UploadState upload, CancellationToken cancellationToken)
    {
        var text = $"📥 Принято файлов: {upload.Paths.Count}.\n" +
                   "Отправляйте .json файлы аккаунтов пачкой, затем нажмите «✅ Выбрать группу».";
        try
        {
            if (upload.CounterMessageId == 0)
            {
                var sent = await TelegramPost(token, "sendMessage",
                    new { chat_id = chatId, text, reply_markup = UploadKeyboard() }, cancellationToken);
                upload.CounterMessageId = sent.GetProperty("message_id").GetInt64();
            }
            else
            {
                await SendOrEdit(token, chatId, upload.CounterMessageId, text, UploadKeyboard(), cancellationToken);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            ReportError("upload counter", exception);
        }
    }

    private async Task ShowUploadGroups(TelegramControlConfiguration configuration, long userId, long chatId,
        CancellationToken cancellationToken)
    {
        var token = configuration.BotToken;
        if (!_uploads.TryGetValue(userId, out var upload) || upload.Paths.Count == 0)
        {
            await SendText(token, chatId, "Сначала отправьте хотя бы один .json файл аккаунта.", UploadKeyboard(), cancellationToken);
            return;
        }
        upload.AwaitingName = false;

        var rows = new List<object[]>();
        foreach (var group in AvailableGroups(configuration, userId))
            rows.Add([Button("upload_to", group, GroupTitle(group))]);
        if (IsSuperAdmin(configuration, userId))
            rows.Add([Button("upload_new", null, "➕ Новая группа")]);
        rows.Add([Button("upload_cancel", null, "✖ Отмена")]);
        var text = rows.Count == 1
            ? "У вас нет групп, в которые можно добавить аккаунты. Попросите главного администратора назначить группу."
            : $"Выберите группу для {upload.Paths.Count} аккаунтов:";
        await SendText(token, chatId, text, new { inline_keyboard = rows }, cancellationToken);
    }

    private async Task BeginNewGroupUpload(TelegramControlConfiguration configuration, long userId, long chatId,
        CancellationToken cancellationToken)
    {
        var token = configuration.BotToken;
        if (!IsSuperAdmin(configuration, userId) || !_uploads.TryGetValue(userId, out var upload) || upload.Paths.Count == 0)
        {
            await SendText(token, chatId,
                "Создавать новые группы может только главный администратор, и только после загрузки файлов.",
                MenuKeyboard(), cancellationToken);
            return;
        }
        upload.AwaitingName = true;
        await SendText(token, chatId,
            $"Введите название новой группы (до {MaxGroupNameLength} символов) одним сообщением:",
            CancelUploadKeyboard(), cancellationToken);
    }

    private async Task FinishUploadWithNewGroup(TelegramControlConfiguration configuration, long userId, long chatId,
        string text, CancellationToken cancellationToken)
    {
        var token = configuration.BotToken;
        if (!_uploads.TryGetValue(userId, out var upload) || !upload.AwaitingName)
            return;
        if (!IsSuperAdmin(configuration, userId))
        {
            upload.AwaitingName = false;
            await SendText(token, chatId, "Создавать новые группы может только главный администратор.",
                UploadKeyboard(), cancellationToken);
            return;
        }

        var name = text.Trim();
        if (name.Length == 0 || name.Length > MaxGroupNameLength || name == TelegramGroupCatalog.AllAccountsKey)
        {
            await SendText(token, chatId,
                $"⚠️ Название группы должно быть от 1 до {MaxGroupNameLength} символов и не равно «*». Введите другое название:",
                CancelUploadKeyboard(), cancellationToken);
            return;
        }
        var exists = AvailableGroups(configuration, userId)
                         .Any(group => string.Equals(group, name, StringComparison.OrdinalIgnoreCase)) ||
                     configuration.GroupManagerIds.Keys
                         .Any(group => string.Equals(group, name, StringComparison.OrdinalIgnoreCase));
        if (exists)
        {
            await SendText(token, chatId, $"⚠️ Группа «{name}» уже есть. Введите другое название:",
                CancelUploadKeyboard(), cancellationToken);
            return;
        }

        upload.AwaitingName = false;
        _uploads.TryRemove(userId, out _);
        CommitUploads(name, upload.Paths);
        await ShowMainMenu(token, userId, chatId, 0, name,
            $"✅ Группа «{name}» создана, добавлено аккаунтов: {upload.Paths.Count}.", cancellationToken);
    }

    private async Task SaveUploadsToGroup(TelegramControlConfiguration configuration, long userId, long chatId,
        long messageId, string group, CancellationToken cancellationToken)
    {
        var token = configuration.BotToken;
        if (group == TelegramGroupCatalog.AllAccountsKey)
        {
            await ShowMainMenu(token, userId, chatId, messageId, group,
                "⚠️ Выберите конкретную группу для добавления аккаунтов.", cancellationToken);
            return;
        }
        if (!_uploads.TryRemove(userId, out var upload) || upload.Paths.Count == 0)
        {
            await ShowMainMenu(token, userId, chatId, messageId, group,
                "⚠️ Нет принятых файлов для добавления.", cancellationToken);
            return;
        }
        CommitUploads(group, upload.Paths);
        await ShowMainMenu(token, userId, chatId, messageId, group,
            $"✅ Добавлено аккаунтов: {upload.Paths.Count} в группу «{GroupTitle(group)}».", cancellationToken);
    }

    private void CommitUploads(string group, IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            // Writes account_group into the capture file so the desktop client sees the same group after restart.
            new AccountSession(path) { AccountGroup = group }.PersistAccountGroup();
        }
        _accounts.SavePaths(_accounts.Load().Concat(paths).Distinct(PathComparer()));
    }

    private async Task CancelUpload(string token, long userId, long chatId, long messageId, CancellationToken cancellationToken)
    {
        if (_uploads.TryRemove(userId, out var upload))
            DeleteUnsaved(upload);
        await SendOrEdit(token, chatId, messageId, "Добавление аккаунтов отменено, файлы не сохранены.",
            MenuKeyboard(), cancellationToken);
    }

    private void DeleteUnsaved(UploadState upload)
    {
        foreach (var path in upload.Paths)
            DeleteStagedFile(path);
        upload.Paths.Clear();
    }

    private void DeleteStagedFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ReportError($"removing account file '{Path.GetFileName(path)}'", exception);
        }
    }

    private async Task ShowDeleteMenu(string token, long userId, long chatId, long messageId, string group,
        CancellationToken cancellationToken)
    {
        var accounts = GetManagedAccounts(group);
        if (accounts.Count == 0)
        {
            await ShowMainMenu(token, userId, chatId, messageId, group, "⚠️ В группе нет аккаунтов для удаления.",
                cancellationToken);
            return;
        }
        var rows = new List<object[]>();
        var shown = Math.Min(accounts.Count, MaxDetailAccounts);
        for (var index = 0; index < shown; index++)
            rows.Add([Button($"{DeletePickPrefix}{index}", group, DisplayName(accounts[index]))]);
        rows.Add([Button("back", group, "Назад")]);
        var text = shown < accounts.Count
            ? $"Выберите аккаунт для удаления (показаны первые {shown} из {accounts.Count}):"
            : "Выберите аккаунт для удаления из группы:";
        await SendOrEdit(token, chatId, messageId, text, new { inline_keyboard = rows }, cancellationToken);
    }

    private async Task PickDelete(TelegramControlConfiguration configuration, long userId, long chatId, long messageId,
        string group, string action, CancellationToken cancellationToken)
    {
        var token = configuration.BotToken;
        var accounts = GetManagedAccounts(group);
        var parsed = int.TryParse(action[DeletePickPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var index);
        if (!parsed || index < 0 || index >= Math.Min(accounts.Count, MaxDetailAccounts))
        {
            await ShowMainMenu(token, userId, chatId, messageId, group,
                "⚠️ Аккаунт не найден. Откройте список удаления заново.", cancellationToken);
            return;
        }

        var account = accounts[index];
        var name = DisplayName(account);
        _pendingDeletes[userId] = new PendingDelete(group, account.Path, name);
        var keyboard = new
        {
            inline_keyboard = new[]
            {
                new[] { Button("delete_yes", group, "🗑 Да, удалить"), Button("back", group, "Отмена") }
            }
        };
        await SendOrEdit(token, chatId, messageId,
            $"Удалить аккаунт «{name}» из группы «{GroupTitle(group)}»?\n" +
            "Файл аккаунта останется на диске, клиент перестанет его учитывать.",
            keyboard, cancellationToken);
    }

    private async Task ConfirmDelete(TelegramControlConfiguration configuration, long userId, long chatId, long messageId,
        string group, CancellationToken cancellationToken)
    {
        var token = configuration.BotToken;
        if (!_pendingDeletes.TryRemove(userId, out var pending) || pending.Group != group)
        {
            await ShowMainMenu(token, userId, chatId, messageId, group,
                "⚠️ Удаление устарело. Выберите аккаунт заново.", cancellationToken);
            return;
        }

        RemoveAccounts([pending.Path]);
        await ShowMainMenu(token, userId, chatId, messageId, group,
            $"✅ Аккаунт «{pending.Name}» удалён из клиента.", cancellationToken);
    }

    private async Task ShowDeleteGroup(string token, long userId, long chatId, long messageId, string group,
        CancellationToken cancellationToken)
    {
        var accounts = GetManagedAccounts(group);
        if (group == TelegramGroupCatalog.AllAccountsKey || accounts.Count == 0)
        {
            await ShowMainMenu(token, userId, chatId, messageId, group, "⚠️ Выберите группу с аккаунтами.",
                cancellationToken);
            return;
        }

        _pendingGroupDeletes[userId] = new PendingGroupDelete(group, accounts.Select(account => account.Path).ToArray());
        var names = string.Join("\n", accounts.Take(MaxDetailAccounts).Select(account => $"• {DisplayName(account)}"));
        if (accounts.Count > MaxDetailAccounts)
            names += $"\n… и ещё {accounts.Count - MaxDetailAccounts}";
        var keyboard = new
        {
            inline_keyboard = new[]
            {
                new[] { Button("delete_group_yes", group, "🗑 Да, удалить всю группу") },
                new[] { Button("back", group, "Отмена") }
            }
        };
        await SendOrEdit(token, chatId, messageId,
            $"Удалить группу «{GroupTitle(group)}» целиком — аккаунтов: {accounts.Count}?\n{names}\n\n" +
            "Аккаунты отключатся и пропадут из клиента, файлы останутся на диске.",
            keyboard, cancellationToken);
    }

    private async Task ConfirmDeleteGroup(TelegramControlConfiguration configuration, long userId, long chatId,
        long messageId, string group, CancellationToken cancellationToken)
    {
        var token = configuration.BotToken;
        if (!_pendingGroupDeletes.TryRemove(userId, out var pending) || pending.Group != group)
        {
            await ShowMainMenu(token, userId, chatId, messageId, group,
                "⚠️ Удаление устарело. Нажмите «Удалить всю группу» ещё раз.", cancellationToken);
            return;
        }

        RemoveAccounts(pending.Paths);
        foreach (var selected in _selectedGroups.Where(pair => pair.Value == group).ToList())
            _selectedGroups.TryRemove(selected.Key, out _);
        await ShowGroups(configuration, userId, chatId, cancellationToken, messageId,
            $"✅ Группа «{GroupTitle(group)}» удалена, аккаунтов: {pending.Paths.Count}.");
    }

    private void RemoveAccounts(IReadOnlyList<string> paths)
    {
        var removed = paths.Select(Path.GetFullPath).ToHashSet(PathComparer());
        _accounts.SavePaths(_accounts.Load().Where(path => !removed.Contains(Path.GetFullPath(path))).ToList());
        // Shuts the backend account down, so no reconnect, farm or automation keeps running for it.
        foreach (var path in paths)
            _backend.TrySend(new { action = "forget", account = path });
        if (_rotation.IsEnabled && !_rotation.HasMembers)
            _rotation.Stop();
    }

    private int CountEnabledStates(IReadOnlyList<ManagedAccount> accounts, string eventType)
    {
        var names = accounts.Select(account => account.Path).ToHashSet(PathComparer());
        var latest = new Dictionary<string, bool>(PathComparer());
        foreach (var line in _events.GetRecent(EventHub.MaxRecentEvents))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String ||
                    typeElement.GetString() != eventType ||
                    !root.TryGetProperty("account", out var accountElement) || accountElement.ValueKind != JsonValueKind.String ||
                    !root.TryGetProperty("enabled", out var enabledElement) ||
                    enabledElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    continue;
                var accountPath = accountElement.GetString() ?? string.Empty;
                if (names.Contains(accountPath))
                    latest[accountPath] = enabledElement.GetBoolean();
            }
            catch (JsonException)
            {
                // A malformed event line must not hide the rest of the status.
            }
        }
        return latest.Values.Count(value => value);
    }

    private static object RotationMenuKeyboard(string group)
    {
        var rows = new List<object[]>();
        rows.Add([Button("rotation_batch_1", group, "Пачка 1"), Button("rotation_batch_2", group, "Пачка 2"), Button("rotation_batch_3", group, "Пачка 3")]);
        rows.Add([Button("rotation_batch_5", group, "Пачка 5"), Button("rotation_batch_10", group, "Пачка 10"), Button("rotation_batch_15", group, "Пачка 15")]);
        rows.Add([Button("rotation_batch_custom", group, "✏️ Пачка: своё число")]);
        rows.Add([Button("rotation_minutes_2", group, "2 мин"), Button("rotation_minutes_3", group, "3 мин"), Button("rotation_minutes_4", group, "4 мин")]);
        rows.Add([Button("rotation_minutes_5", group, "5 мин"), Button("rotation_minutes_10", group, "10 мин"), Button("rotation_minutes_15", group, "15 мин")]);
        rows.Add([Button("rotation_minutes_custom", group, "✏️ Интервал: своё число")]);
        rows.Add([Button("rotation_on", group, "🔁 Ротация ВКЛ"), Button("rotation_off", group, "⏹ Ротация ВЫКЛ")]);
        rows.Add([Button("summary", group, "↩️ Назад")]);
        return new { inline_keyboard = rows };
    }

    private static object RotationInputKeyboard(string group) => new
    {
        inline_keyboard = new[]
        {
            new[] { Button("rotation_menu", group, "↩️ Отмена") }
        }
    };

    private async Task ShowRotationMenu(string token, long userId, long chatId, long messageId, string group,
        string? notice, CancellationToken cancellationToken)
    {
        _selectedGroups[userId] = group;
        var configuration = _settings.Current;
        var status = _rotation.Status;
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(notice))
        {
            lines.Add(notice);
            lines.Add(string.Empty);
        }
        lines.Add($"Настройка ротации «Стройка + Тренировка» (группа «{GroupTitle(group)}»):");
        lines.Add($"Пачка: {configuration.RotationBatchSize} акк.");
        lines.Add($"Интервал: {configuration.RotationBatchMinutes} мин.");
        lines.Add($"Состояние: {(status.Enabled ? "🟢 ВКЛ" : "🔴 ВЫКЛ")}");
        await SendOrEdit(token, chatId, messageId, string.Join("\n", lines), RotationMenuKeyboard(group),
            cancellationToken);
    }

    private async Task BeginRotationInput(string token, long userId, long chatId, string group,
        RotationParameter parameter, CancellationToken cancellationToken)
    {
        _pendingRotationInputs[userId] = new PendingRotationInput(group, parameter);
        await SendText(token, chatId, RotationPrompt(parameter), RotationInputKeyboard(group), cancellationToken);
    }

    private static string RotationPrompt(RotationParameter parameter) => parameter == RotationParameter.Batch
        ? $"Отправьте число аккаунтов в пачке ротации от 1 до {GrowUpRotationService.MaxBatchSize}."
        : $"Отправьте интервал ротации в минутах от 1 до {GrowUpRotationService.MaxMinutes}.";

    private async Task HandleRotationInput(TelegramControlConfiguration configuration, long userId, long chatId,
        PendingRotationInput pending, string text, CancellationToken cancellationToken)
    {
        var max = pending.Parameter == RotationParameter.Batch
            ? GrowUpRotationService.MaxBatchSize
            : GrowUpRotationService.MaxMinutes;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 1 || value > max)
        {
            await SendText(configuration.BotToken, chatId,
                $"Нужно целое число от 1 до {max}. Отправьте другое число или нажмите «Отмена».",
                RotationInputKeyboard(pending.Group), cancellationToken);
            return;
        }
        _pendingRotationInputs.TryRemove(userId, out _);
        var notice = ApplyRotationValue(pending.Parameter, value);
        await ShowRotationMenu(configuration.BotToken, userId, chatId, 0, pending.Group, notice, cancellationToken);
    }

    private async Task SaveRotationValue(TelegramControlConfiguration configuration, long userId, long chatId,
        long messageId, string group, RotationParameter parameter, int value, CancellationToken cancellationToken)
    {
        var notice = ApplyRotationValue(parameter, value);
        await ShowRotationMenu(configuration.BotToken, userId, chatId, messageId, group, notice, cancellationToken);
    }

    private string ApplyRotationValue(RotationParameter parameter, int value)
    {
        var updated = _settings.Current.Copy();
        if (parameter == RotationParameter.Batch)
            updated.RotationBatchSize = value;
        else
            updated.RotationBatchMinutes = value;
        _settings.Save(updated);
        _rotation.UpdateBatchSettings(updated.RotationBatchSize, updated.RotationBatchMinutes);
        var label = parameter == RotationParameter.Batch
            ? $"Пачка ротации: {value} акк."
            : $"Интервал ротации: {value} мин.";
        return _rotation.IsEnabled ? $"✅ {label} Применится со следующей пачкой." : $"✅ {label}";
    }

    private static bool TryParseRotationPreset(string action, out RotationParameter parameter, out int value)
    {
        parameter = RotationParameter.Batch;
        value = 0;
        string suffix;
        if (action.StartsWith(RotationBatchPrefix, StringComparison.Ordinal))
            suffix = action[RotationBatchPrefix.Length..];
        else if (action.StartsWith(RotationMinutesPrefix, StringComparison.Ordinal))
        {
            parameter = RotationParameter.Minutes;
            suffix = action[RotationMinutesPrefix.Length..];
        }
        else
            return false;
        if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out value))
            return false;
        var presets = parameter == RotationParameter.Batch ? RotationBatchPresets : RotationMinutePresets;
        return presets.Contains(value);
    }

    /// <summary>Sends help mode and the auto-help flag; the flag is enabled only for a non-disabled mode.</summary>
    private bool SendAllianceHelp(string accountPath, string mode)
    {
        var modeSent = _backend.TrySend(new { action = "alliance_help_mode", account = accountPath, mode });
        var flagSent = _backend.TrySend(new { action = "alliance_auto_help", account = accountPath, enabled = mode != "disabled" });
        return modeSent && flagSent;
    }

    private static object GrowUpTargetsCommand(ManagedAccount account) => new
    {
        action = "growup_targets",
        account = account.Path,
        research = account.Session.GrowUpResearchTarget,
        heroes = account.Session.GrowUpHeroesTarget
    };

    private static string HelpNotice(string mode, int total, int applied) => mode == "disabled"
        ? $"Автопомощь альянсу выключена для {total} аккаунтов (подключённых обновлено: {applied})."
        : $"Помощь альянсу «{HelpModeLabel(mode)}» сохранена для {total} аккаунтов (подключённых обновлено: {applied}).";

    private static string HelpModeLabel(string mode) => mode switch
    {
        "fast" => "быстро",
        "human" => "человек",
        "instant" => "мгновенно",
        _ => mode
    };

    private void OnAccountConnected(string accountPath)
    {
        // The backend clears help and farm state on every connect, so they are re-applied here even without the GUI.
        _ = Task.Run(() =>
        {
            try
            {
                var mode = new AccountSession(accountPath).AllianceHelpMode;
                if (mode != "disabled")
                    SendAllianceHelp(accountPath, mode);
                if (LoadFarmSettings(accountPath).Enabled)
                    _backend.TrySend(BuildFarmToggleCommand(accountPath, enable: true));
            }
            catch (Exception exception)
            {
                ReportError($"re-applying settings after connect for {accountPath}", exception);
            }
        });
    }

    private static string FarmSummary(IReadOnlyList<AutoFarmSettings> plans, int total)
    {
        var farming = plans.Where(plan => plan.Enabled).ToList();
        if (farming.Count == 0)
            return "🔴 ВЫКЛ";
        var resources = farming
            .SelectMany(plan => plan.Slots.Where(slot => slot.Enabled))
            .Select(FarmSlotResourceName)
            .Where(name => name.Length > 0)
            .Distinct()
            .Select(ResourceLabel)
            .ToList();
        return $"🟢 {farming.Count}/{total}" + (resources.Count > 0 ? $" ({string.Join(", ", resources)})" : string.Empty);
    }

    private static string FarmSlotResourceName(AutoFarmSlotPlan slot) => slot.RandomResource
        ? "random"
        : slot.Resource switch
        {
            1u => "food",
            2u => "wood",
            3u => "steel",
            4u => "oil",
            _ => string.Empty
        };

    private static string ModuleSummary(int enabled, int total) =>
        enabled > 0 ? $"🟢 {enabled}/{total}" : $"🔴 0/{total}";

    private static string FlagSummary(int enabled, int total) =>
        enabled == 0 ? "🔴 ВЫКЛ" : enabled == total ? "🟢 ВКЛ" : $"🟡 частично {enabled}/{total}";

    private static string HelpSummary(IReadOnlyList<ManagedAccount> accounts, int total)
    {
        var modes = accounts.Select(account => account.Session.AllianceHelpMode)
            .Where(mode => mode != "disabled")
            .ToList();
        if (modes.Count == 0)
            return "🔴 ВЫКЛ";
        var distinct = modes.Distinct().ToList();
        var label = distinct.Count == 1 ? HelpModeLabel(distinct[0]) : "смешанно";
        return $"🟢 {modes.Count}/{total} ({label})";
    }

    private static object UploadKeyboard() => new
    {
        inline_keyboard = new[]
        {
            new[] { Button("upload_choose", null, "✅ Выбрать группу") },
            new[] { Button("upload_cancel", null, "✖ Отмена") }
        }
    };

    private static object CancelUploadKeyboard() => new
    {
        inline_keyboard = new[]
        {
            new[] { Button("upload_cancel", null, "✖ Отмена") }
        }
    };

    private static string SafeFileStem(string fileName)
    {
        const int maxStemLength = 40;
        var stem = Path.GetFileNameWithoutExtension(fileName) ?? string.Empty;
        var safe = new string(stem
            .Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_')
            .Take(maxStemLength)
            .ToArray());
        return safe.Length == 0 ? "account" : safe;
    }

    private static string DisplayName(ManagedAccount account)
    {
        var name = account.Session.Name;
        return string.IsNullOrWhiteSpace(name) ? Path.GetFileName(account.Path) : name;
    }

    private static string Redact(string text, string token) => text.Replace(token, "***", StringComparison.Ordinal);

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
        var amountText = transfer.Resource == "all"
            ? $"по {FormatMillions(transfer.Units)} млн. каждого ресурса"
            : $"{ResourceLabel(transfer.Resource)} — {FormatMillions(transfer.Units)} млн.";
        await SendText(configuration.BotToken, chatId,
            $"Подтвердите: {amountText} в сумме со всех подключённых аккаунтов получателю {transfer.TargetId:N0}, группа «{GroupTitle(transfer.Group)}».",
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
            use_bag_resources = true,
            split_total = true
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
            $"Массовая отправка запущена с {accounts.Length} аккаунтов, объём делится между ними. Сообщу результат по завершении.",
            cancellationToken);
        var requested = new[] { command.food_amount, command.wood_amount, command.steel_amount, command.oil_amount };
        _ = NotifyBulkCompletion(configuration.BotToken, chatId, transfer.Group, transfer.TargetId, requested,
            subscription, cancellationToken);
    }

    private async Task NotifyBulkCompletion(string token, long chatId, string group, ulong targetId,
        ulong[] requested, EventSubscription subscription, CancellationToken cancellationToken)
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
                        // The fleet's own totals are exact even if per-account events were dropped.
                        if (root.TryGetProperty("food_sent", out _))
                        {
                            food = ReadUInt(root, "food_sent");
                            wood = ReadUInt(root, "wood_sent");
                            steel = ReadUInt(root, "steel_sent");
                            oil = ReadUInt(root, "oil_sent");
                        }
                        var sent = new[] { food, wood, steel, oil };
                        var names = new[] { "еда", "дерево", "сталь", "нефть" };
                        var shortfall = string.Join(", ", Enumerable.Range(0, sent.Length)
                            .Where(index => sent[index] < requested[index])
                            .Select(index => $"{names[index]} {FormatMillions(requested[index] - sent[index])} млн."));
                        var header = shortfall.Length == 0
                            ? "✅ Массовая отправка завершена."
                            : "⚠️ Массовая отправка завершена не полностью.";
                        var shortfallLine = shortfall.Length == 0
                            ? string.Empty
                            : $"\nНе отправлено: {shortfall} (не хватило запасов или лимита Торгового поста, " +
                              "нет Торгового поста или получатель в другом регионе).";
                        await SendText(token, chatId,
                            $"{header} Отправляли аккаунтов: {count}. Получатель: {targetId:N0}.\n" +
                            $"Отправлено: еда {FormatMillions(food)}, дерево {FormatMillions(wood)}, сталь {FormatMillions(steel)}, нефть {FormatMillions(oil)} млн." +
                            shortfallLine + failureLines,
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

    // Only the owner's choice decides which group headless mode brings online.
    private void RememberGroup(long userId, string group)
    {
        if (!IsSuperAdmin(_settings.Current, userId))
            return;
        try
        {
            _settings.RememberGroup(group);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ReportError("saving the selected group", exception);
        }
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

    private async Task<JsonElement> TelegramPost(string token, string method, object payload, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(BotUri(token, method), payload, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Telegram {method} returned HTTP {(int)response.StatusCode}: {body}");
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            throw new HttpRequestException($"Telegram {method} returned an unsuccessful response: {body}");
        return document.RootElement.TryGetProperty("result", out var result) ? result.Clone() : document.RootElement.Clone();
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

    /// <summary>Keeps the latest warehouse and bag state of every account, so totals do not depend on the recent-events window.</summary>
    private async Task ConsumeResourceEventsAsync(CancellationToken stoppingToken)
    {
        using var subscription = _events.Subscribe();
        try
        {
            while (await subscription.Reader.WaitToReadAsync(stoppingToken))
            {
                while (subscription.Reader.TryRead(out var line))
                    TrackResourceEvent(line);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ReportError("resource totals", exception);
        }
    }

    private void TrackResourceEvent(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("account", out var accountElement) || accountElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("known", out var known) || known.ValueKind != JsonValueKind.True)
                return;
            var accountPath = accountElement.GetString() ?? string.Empty;
            var eventType = root.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()
                : null;
            var now = DateTimeOffset.UtcNow;
            if (eventType == "player_base")
            {
                _warehouseByAccount[accountPath] = new ResourceSnapshot(ReadUInt(root, "food"), ReadUInt(root, "wood"),
                    ReadUInt(root, "steel"), ReadUInt(root, "oil"), now);
            }
            else if (eventType == "bag_items" && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                var (food, wood, steel, oil) = ReadBagResources(items);
                _bagByAccount[accountPath] = new ResourceSnapshot(food, wood, steel, oil, now);
            }
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>Sums resource packs in the bag using the same item table as bag auto-unpack.</summary>
    private static (ulong Food, ulong Wood, ulong Steel, ulong Oil) ReadBagResources(JsonElement items)
    {
        ulong food = 0, wood = 0, steel = 0, oil = 0;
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
                case "food": food = Add(food, amount); break;
                case "wood": wood = Add(wood, amount); break;
                case "steel": steel = Add(steel, amount); break;
                case "oil": oil = Add(oil, amount); break;
            }
        }
        return (food, wood, steel, oil);
    }

    private ResourceTotals ReadResourceTotals(IReadOnlyList<ManagedAccount> accounts)
    {
        var names = accounts.Select(account => account.Path).ToHashSet(PathComparer());
        ulong warehouseFood = 0, warehouseWood = 0, warehouseSteel = 0, warehouseOil = 0;
        ulong bagFood = 0, bagWood = 0, bagSteel = 0, bagOil = 0;
        var knownAccounts = 0;
        foreach (var account in names)
        {
            var known = false;
            if (_warehouseByAccount.TryGetValue(account, out var stored))
            {
                known = true;
                warehouseFood = Add(warehouseFood, stored.Food);
                warehouseWood = Add(warehouseWood, stored.Wood);
                warehouseSteel = Add(warehouseSteel, stored.Steel);
                warehouseOil = Add(warehouseOil, stored.Oil);
            }
            if (_bagByAccount.TryGetValue(account, out var bag))
            {
                known = true;
                bagFood = Add(bagFood, bag.Food);
                bagWood = Add(bagWood, bag.Wood);
                bagSteel = Add(bagSteel, bag.Steel);
                bagOil = Add(bagOil, bag.Oil);
            }
            if (known)
                knownAccounts++;
        }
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
        "random" => "рандом",
        _ => resource
    };

    private static AutoFarmSettings LoadFarmSettings(string accountPath)
    {
        var settings = new AutoFarmSettings();
        var store = new AutoFarmPlanStore(AutoFarmPlanStore.PathFor(AccountStore.DefaultRegistryPath));
        store.LoadInto(AutoFarmPlanStore.KeyFor(accountPath), settings);
        return settings;
    }

    private static void ApplyFarmResource(AutoFarmSettings settings, string resource, int accountIndex)
    {
        if (resource == "random")
        {
            if (!settings.ApplyFarmResourceMode("random", accountIndex))
                throw new InvalidOperationException("AutoFarmSettings rejected the random farm resource mode.");
            return;
        }

        // "auto" rotates food/wood/steel/oil across slots so one account gathers every resource type.
        for (var index = 0; index < settings.Slots.Count; index++)
        {
            settings.Slots[index].RandomResource = false;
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
        _backend.AccountConnected -= OnAccountConnected;
        _http.Dispose();
        base.Dispose();
    }
}
