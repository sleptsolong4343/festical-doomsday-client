using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FesticalDoomsday.Client.Models;
using FesticalDoomsday.Client.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace FesticalDoomsday.Client.Tests;

public class TelegramCallbackAnswerTests
{
    [Fact]
    public async Task ButtonsAreAnsweredWhileAnEarlierActionIsStillRunning()
    {
        var directory = Directory.CreateTempSubdirectory("fd-telegram-").FullName;
        try
        {
            var settings = new TelegramControlSettingsStore(Path.Combine(directory, "telegram-control.json"));
            settings.Save(new TelegramControlConfiguration { BotToken = "test-token", SuperAdminIds = [1] });
            var backend = new IdleBackend();
            var accounts = new AccountStore(Path.Combine(directory, "accounts.json"));
            using var rotation = new GrowUpRotationService(backend, () => accounts.Load());
            var handler = new SlowTelegramHandler(Presses("menu", "menu"), hangReplies: true);
            using var bot = new TelegramControlBotService(settings, accounts, backend, new EventHub(), rotation,
                NullLogger<TelegramControlBotService>.Instance, handler);

            await bot.StartAsync(CancellationToken.None);
            try
            {
                // The first menu reply never completes, so the first action keeps running.
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (handler.Answered.Count < 2 && DateTime.UtcNow < deadline)
                    await Task.Delay(20);

                Assert.Equal(2, handler.Answered.Count);
            }
            finally
            {
                await bot.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DeletingAGroupForgetsOnlyItsAccounts()
    {
        var directory = Directory.CreateTempSubdirectory("fd-telegram-").FullName;
        try
        {
            var settings = new TelegramControlSettingsStore(Path.Combine(directory, "telegram-control.json"));
            settings.Save(new TelegramControlConfiguration { BotToken = "test-token", SuperAdminIds = [1] });
            var paths = new[] { "a", "b", "c" }.Select(name => Path.Combine(directory, name + ".json")).ToArray();
            foreach (var path in paths)
                File.WriteAllText(path, """{"device_id":"d","ls_request":{"account":1,"web_session":"s","udid":"u"}}""");
            new AccountSession(paths[0]) { AccountGroup = "Karma" }.PersistAccountGroup();
            new AccountSession(paths[1]) { AccountGroup = "Karma" }.PersistAccountGroup();
            var accounts = new AccountStore(Path.Combine(directory, "accounts.json"));
            accounts.SavePaths(paths);
            var token = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("karma")), 0, 6).ToLowerInvariant();
            var backend = new IdleBackend();
            using var rotation = new GrowUpRotationService(backend, () => accounts.Load());
            var handler = new SlowTelegramHandler(Presses($"delete_group:{token}", $"delete_group_yes:{token}"),
                hangReplies: false);
            using var bot = new TelegramControlBotService(settings, accounts, backend, new EventHub(), rotation,
                NullLogger<TelegramControlBotService>.Instance, handler);

            await bot.StartAsync(CancellationToken.None);
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (backend.Sent.Count < 2 && DateTime.UtcNow < deadline)
                    await Task.Delay(20);
            }
            finally
            {
                await bot.StopAsync(CancellationToken.None);
            }

            Assert.Equal([paths[2]], accounts.Load());
            Assert.Equal(2, backend.Sent.Count(command => command.Contains("\"forget\"")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string Presses(params string[] data) =>
        "{\"ok\":true,\"result\":[" + string.Join(",", data.Select((value, index) =>
            "{\"update_id\":" + (10 + index) + ",\"callback_query\":{\"id\":\"" + index + "\",\"data\":\"" + value +
            "\",\"from\":{\"id\":1},\"message\":{\"message_id\":5,\"chat\":{\"id\":1}}}}")) +
        "]}";

    private sealed class SlowTelegramHandler(string updates, bool hangReplies) : HttpMessageHandler
    {
        private int _polls;

        public ConcurrentQueue<string> Answered { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var method = request.RequestUri!.Segments[^1];
            if (method == "getUpdates" && Interlocked.Increment(ref _polls) == 1)
                return Json(updates);
            if (method == "answerCallbackQuery")
            {
                Answered.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
                return Json("""{"ok":true,"result":true}""");
            }

            if (!hangReplies && method != "getUpdates")
                return Json("""{"ok":true,"result":true}""");

            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new OperationCanceledException(cancellationToken);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class IdleBackend : ITelegramControlBackend
    {
        public event Action<string>? AccountConnected
        {
            add { }
            remove { }
        }

        public ConcurrentQueue<string> Sent { get; } = new();

        public bool TrySend(object command)
        {
            Sent.Enqueue(JsonSerializer.Serialize(command));
            return true;
        }

        public bool IsConnected(string account) => false;
    }
}
