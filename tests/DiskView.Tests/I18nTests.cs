using System.Text.Json;
using System.Text.RegularExpressions;
using DiskView.Core.I18n;
using Xunit;

namespace DiskView.Tests;

public sealed partial class I18nTests
{
    private static readonly object LocaleLock = new();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "po", "LINGUAS")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root with po/LINGUAS.");
    }

    private static string? FindAvailableUtf8Locale()
    {
        var previous = I18n.QueryLocale() ?? "C";
        try
        {
            string[] candidates =
            [
                "en_US.UTF-8", "de_DE.UTF-8", "fr_FR.UTF-8", "es_ES.UTF-8", "it_IT.UTF-8",
                "ru_RU.UTF-8", "pl_PL.UTF-8", "ko_KR.UTF-8", "ja_JP.UTF-8", "zh_CN.UTF-8", "C.UTF-8",
            ];
            foreach (var candidate in candidates)
            {
                if (I18n.TrySetLocale(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }
        finally
        {
            _ = I18n.TrySetLocale(previous);
        }
    }

    private static void WithLanguage(string language, string locale, Action action)
    {
        lock (LocaleLock)
        {
            var prevLang = Environment.GetEnvironmentVariable("LANGUAGE");
            var prevLcAll = Environment.GetEnvironmentVariable("LC_ALL");
            var prevLocale = I18n.QueryLocale() ?? "C";
            var poDir = Path.Combine(FindRepoRoot(), "po");
            try
            {
                I18n.SetProcessEnv("LC_ALL", locale);
                I18n.SetProcessEnv("LANGUAGE", language);
                _ = I18n.TrySetLocale("C");
                I18n.Setup(poDir);
                action();
            }
            finally
            {
                I18n.SetProcessEnv("LANGUAGE", prevLang);
                I18n.SetProcessEnv("LC_ALL", prevLcAll);
                _ = I18n.TrySetLocale(prevLocale);
            }
        }
    }

    [Fact]
    public void LoadsCompleteCatalogsWithPlaceholdersAndPlurals()
    {
        var locale = FindAvailableUtf8Locale();
        if (locale is null || locale == "C.UTF-8")
        {
            // Catalog loading with LANGUAGE requires a non-C locale on glibc.
            return;
        }

        var root = FindRepoRoot();
        var potFiles = File.ReadAllLines(Path.Combine(root, "po", "POTFILES"))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToList();
        var source = string.Join('\n', potFiles.Select(file => File.ReadAllText(Path.Combine(root, file))));
        var sourceMessages = TranslateCallRegex().Matches(source)
            .Select(m => JsonSerializer.Deserialize<string>(m.Groups[1].Value)!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(sourceMessages);

        var expectedHeadings = new Dictionary<string, string>
        {
            ["de"] = "Laufwerke & Partitionen",
            ["en"] = "Drives & Partitions",
            ["fr"] = "Disques et partitions",
            ["es"] = "Unidades y particiones",
            ["zh_CN"] = "驱动器与分区",
            ["ru"] = "Накопители и разделы",
            ["it"] = "Unità e partizioni",
            ["pl"] = "Dyski i partycje",
            ["ko"] = "드라이브 및 파티션",
            ["ja"] = "ドライブとパーティション",
        };

        var cognates = new HashSet<(string Language, string Message)>
        {
            ("de", "Status"),
        };

        foreach (var (language, heading) in expectedHeadings)
        {
            WithLanguage(language, locale, () =>
            {
                Assert.Equal(heading, I18n.Translate("Drives & Partitions"));
                foreach (var message in sourceMessages)
                {
                    var translated = I18n.Translate(message);
                    var expectedPlaceholders = PlaceholderRegex().Matches(message).Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal).ToArray();
                    var actualPlaceholders = PlaceholderRegex().Matches(translated).Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal).ToArray();
                    Assert.Equal(expectedPlaceholders, actualPlaceholders);
                    if (language != "en" && !cognates.Contains((language, message)))
                    {
                        Assert.NotEqual(message, translated);
                    }
                }

                var formatted = I18n.Translate("%{size} used (%{percent} %%)", ("size", "42 GiB"), ("percent", 12.5));
                Assert.Contains("42 GiB", formatted, StringComparison.Ordinal);
                Assert.Contains("12.5 %", formatted, StringComparison.Ordinal);
                Assert.DoesNotContain("%%", formatted, StringComparison.Ordinal);
            });
        }

        WithLanguage("ru", locale, () =>
        {
            Assert.Equal("1 накопитель", I18n.TranslateCount("%{count} drive", "%{count} drives", 1));
            Assert.Equal("2 накопителя", I18n.TranslateCount("%{count} drive", "%{count} drives", 2));
            Assert.Equal("5 накопителей", I18n.TranslateCount("%{count} drive", "%{count} drives", 5));
            Assert.Equal("21 накопитель", I18n.TranslateCount("%{count} drive", "%{count} drives", 21));
        });

        WithLanguage("pl", locale, () =>
        {
            Assert.Equal("1 dysk", I18n.TranslateCount("%{count} drive", "%{count} drives", 1));
            Assert.Equal("2 dyski", I18n.TranslateCount("%{count} drive", "%{count} drives", 2));
            Assert.Equal("5 dysków", I18n.TranslateCount("%{count} drive", "%{count} drives", 5));
            Assert.Equal("22 dyski", I18n.TranslateCount("%{count} drive", "%{count} drives", 22));
        });

        WithLanguage("zz:fr:de", locale, () => Assert.Equal("Actualiser", I18n.Translate("Refresh")));
        WithLanguage("zz", locale, () => Assert.Equal("Refresh", I18n.Translate("Refresh")));
    }

    [Fact]
    public void FallsBackToEnglishForCLocaleAndUnavailableLocale()
    {
        WithLanguage("de", "C", () => Assert.Equal("Refresh", I18n.Translate("Refresh")));
        WithLanguage("de", "zz_INVALID.UTF-8", () => Assert.Equal("Refresh", I18n.Translate("Refresh")));
    }

    [GeneratedRegex(@"\bTranslate\((""(?:[^""\\]|\\.)*"")")]
    private static partial Regex TranslateCallRegex();

    [GeneratedRegex(@"%\{\w+\}")]
    private static partial Regex PlaceholderRegex();
}
