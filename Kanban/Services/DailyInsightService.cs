using System.Globalization;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;

namespace Kanban.Services
{
    public record DailyInsight(string Date, string Title, string Body, string? TitleTr, string? BodyTr);

    public interface IDailyInsightService
    {
        Task<DailyInsight> GetToday(CancellationToken cancellationToken = default);
    }

    // One Claude call per day; the result is kept in memory and in App_Data so restarts don't trigger new calls.
    public class DailyInsightService : IDailyInsightService
    {
        private const string Model = "claude-opus-5-5";
        private const int TitleMaxLength = 80;
        private const int BodyMaxLength = 600;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(30);

        private const string SystemPrompt = """
            You write the "note of the day" for Kanflow, a Kanban board that people use to plan their work.
            Given today's date, write one short note with a title and a paragraph. Choose one of these:
            - A well-known, verifiable event, discovery, birthday or observance tied to today's calendar date, with a line on why it still matters.
            - An encouraging thought about focus, planning, teamwork, learning or finishing work, with a short explanation of how to apply it today.
            Only state facts you are certain of; if you are unsure about a date, write the encouraging thought instead.
            Avoid politics, religion, wars, disasters and anything sad or divisive.
            Write title and body in English. The title is at most 60 characters and has no quotation marks around it.
            The paragraph is 2 to 4 sentences, at most 450 characters, in a warm and plain tone.
            Also give title_tr and body_tr: a natural Turkish translation of the same title and paragraph, with the same limits.
            """;

        private static readonly DailyInsight[] Fallbacks =
        [
            new("", "Small steps still count", "Big projects rarely move in leaps. Pick one card you can finish today and move it to done; a short list of finished work builds more momentum than a long list of started work.",
                "Küçük adımlar da sayılır", "Büyük projeler nadiren sıçramalarla ilerler. Bugün bitirebileceğin bir kart seç ve onu tamamlananlara taşı; kısa bir bitmiş işler listesi, uzun bir başlanmış işler listesinden daha fazla ivme kazandırır."),
            new("", "Make the next step obvious", "A task feels heavy when its first step is unclear. Before you start, rewrite your card so it begins with a verb, like \"Draft the intro\" or \"Call the supplier\", and starting gets easier.",
                "Sonraki adımı netleştir", "İlk adımı belirsiz olan bir iş ağır gelir. Başlamadan önce kartını \"Girişi taslakla\" ya da \"Tedarikçiyi ara\" gibi bir fiille başlayacak şekilde yeniden yaz; başlamak kolaylaşır."),
            new("", "Limit work in progress", "Starting is easy; finishing is where value appears. Try keeping no more than three cards in progress today, and pull a new one only when another is done.",
                "Devam eden işleri sınırla", "Başlamak kolaydır; değer bitirince ortaya çıkar. Bugün devam eden kartları üçle sınırlamayı dene ve yenisini ancak biri bitince al."),
            new("", "Plan the day, not the week", "Long plans change, but today is close enough to see clearly. Spend two minutes choosing the three cards that matter most today, and let the rest wait.",
                "Haftayı değil, günü planla", "Uzun planlar değişir ama bugün net görülecek kadar yakın. İki dakikanı bugün en önemli üç kartı seçmeye ayır, gerisi beklesin."),
            new("", "Share what is blocking you", "A stuck card often waits on someone else's answer. Leave a comment or assign it to the person who can unblock it; a quick message can save a day of waiting.",
                "Seni neyin durdurduğunu paylaş", "Takılan bir kart çoğu zaman başka birinin cevabını bekler. Bir yorum bırak ya da kartı engeli kaldırabilecek kişiye ata; kısa bir mesaj bir günlük beklemeyi önleyebilir."),
            new("", "Celebrate finished work", "The done column is a record of progress. Take a moment to look at what moved there this week; noticing it makes the next card feel lighter.",
                "Biten işleri kutla", "Tamamlananlar kolonu ilerlemenin kaydıdır. Bu hafta oraya nelerin taşındığına bir göz at; bunu fark etmek sıradaki kartı hafifletir."),
            new("", "Rest is part of the plan", "Focus comes in waves. Short breaks between tasks help you return with fresh eyes, so schedule them like any other card.",
                "Dinlenmek de planın parçası", "Odak dalgalar halinde gelir. İşler arasındaki kısa molalar zihnini tazeler; onları da diğer kartlar gibi planına ekle."),
        ];

        private readonly AnthropicClient? _client;
        private readonly ILogger<DailyInsightService> _logger;
        private readonly TimeProvider _time;
        private readonly string _cachePath;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private DailyInsight? _cached;
        private DateTime _retryAfter = DateTime.MinValue;

        public DailyInsightService(IConfiguration config, ILogger<DailyInsightService> logger, TimeProvider time, IWebHostEnvironment env)
        {
            _logger = logger;
            _time = time;
            _cachePath = Path.Combine(env.ContentRootPath, "App_Data", "daily-insight.json");

            var apiKey = config["Anthropic:ApiKey"];
            if (string.IsNullOrWhiteSpace(apiKey)) apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");

            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _logger.LogWarning("Anthropic:ApiKey is not set; the daily note uses the built-in list.");
                return;
            }
            _client = new AnthropicClient { ApiKey = apiKey };
        }

        public async Task<DailyInsight> GetToday(CancellationToken cancellationToken = default)
        {
            var now = _time.LocalNow();
            var today = DateOnly.FromDateTime(now).ToString("yyyy-MM-dd");
            if (_cached?.Date == today) return _cached;

            await _lock.WaitAsync(cancellationToken);
            try
            {
                if (_cached?.Date == today) return _cached;

                var stored = await ReadStored();
                if (stored?.Date == today) return _cached = stored;

                if (_client == null || now < _retryAfter) return Fallback(now);

                try
                {
                    var insight = await Generate(now, today);
                    await Store(insight);
                    return _cached = insight;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not generate the daily note; using the built-in list for now.");
                    _retryAfter = now + RetryDelay;
                    return Fallback(now);
                }
            }
            finally
            {
                _lock.Release();
            }
        }

        private async Task<DailyInsight> Generate(DateTime now, string today)
        {
            using var timeout = new CancellationTokenSource(RequestTimeout);

            var response = await _client!.Beta.Messages.Create(new MessageCreateParams
            {
                Model = Model,
                MaxTokens = 4000,
                Betas = [AnthropicBeta.ServerSideFallback2026_07_01],
                Fallbacks = new Default(),
                System = SystemPrompt,
                OutputConfig = new BetaOutputConfig
                {
                    Effort = Effort.Low,
                    Format = new BetaJsonOutputFormat
                    {
                        Schema = new Dictionary<string, JsonElement>
                        {
                            ["type"] = JsonSerializer.SerializeToElement("object"),
                            ["properties"] = JsonSerializer.SerializeToElement(new
                            {
                                title = new { type = "string" },
                                body = new { type = "string" },
                                title_tr = new { type = "string" },
                                body_tr = new { type = "string" },
                            }),
                            ["required"] = JsonSerializer.SerializeToElement(new[] { "title", "body", "title_tr", "body_tr" }),
                            ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
                        },
                    },
                },
                Messages = [new BetaUserMessageParam { Content = $"Today is {now.ToString("dddd, d MMMM yyyy", CultureInfo.InvariantCulture)}." }],
            }, timeout.Token);

            if (response.StopReason == "refusal")
                throw new InvalidOperationException("The daily note request was declined.");

            var json = response.Content.Select(b => b.Value).OfType<BetaTextBlock>().FirstOrDefault()?.Text
                ?? throw new InvalidOperationException("The daily note response had no text.");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var title = Clean(root.GetProperty("title").GetString(), TitleMaxLength);
            var body = Clean(root.GetProperty("body").GetString(), BodyMaxLength);
            var titleTr = Clean(root.GetProperty("title_tr").GetString(), TitleMaxLength);
            var bodyTr = Clean(root.GetProperty("body_tr").GetString(), BodyMaxLength);
            if (title.Length == 0 || body.Length == 0 || titleTr.Length == 0 || bodyTr.Length == 0)
                throw new InvalidOperationException("The daily note response was empty.");

            return new DailyInsight(today, title, body, titleTr, bodyTr);
        }

        private static string Clean(string? text, int maxLength)
        {
            var value = (text ?? "").Trim().Trim('"').Trim();
            return value.Length > maxLength ? value[..maxLength].TrimEnd() + "…" : value;
        }

        private static DailyInsight Fallback(DateTime now)
        {
            var pick = Fallbacks[now.DayOfYear % Fallbacks.Length];
            return pick with { Date = DateOnly.FromDateTime(now).ToString("yyyy-MM-dd") };
        }

        private async Task<DailyInsight?> ReadStored()
        {
            try
            {
                if (!File.Exists(_cachePath)) return null;
                await using var stream = File.OpenRead(_cachePath);
                return await JsonSerializer.DeserializeAsync<DailyInsight>(stream);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the stored daily note.");
                return null;
            }
        }

        private async Task Store(DailyInsight insight)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
                await File.WriteAllTextAsync(_cachePath, JsonSerializer.Serialize(insight));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not store the daily note; it stays in memory only.");
            }
        }
    }
}
