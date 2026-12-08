using System.IO;
using System.Text.RegularExpressions;
using ApexHUD.Core.RaceControl;

namespace ApexHUD.Tests.Compliance;

/// <summary>
/// COMP-03 (docs/race-control/02-IRACING-COMPLIANCE.md §1 and §8): README.md and ComplianceText must explain passive
/// SDK reading and the residual account risk, and must never claim iRacing approval or protection from a ban (RU and EN).
/// The claim detector is an independent list of regular expressions written here; its own correctness is pinned by
/// literal positive and negative examples, so a green file scan means "no known claim form", not "compliant".
/// </summary>
[Trait("Category", "Compliance")]
public sealed class ComplianceTextTests
{
    // Start of a word that is not negated right before it: "не одобрен", "is not approved", "has not been approved",
    // "no guarantee" are disclaimers, not claims.
    private const string NotNegated = @"(?<!(?:\bне|\bни|\bнет|\bбез|\bnot|\bno|\bnever|\bnor|\bwithout|n't)\s+(?:\w+\s+)?)\b";
    private const string Gap = @"(?:\S+\s+){0,2}?";
    // COMP-02M: no negation anywhere earlier in the same sentence (up to 60 characters back) — "there is no guarantee that
    // your account is safe", "нет гарантии, что аккаунт в безопасности" are disclaimers.
    private const string EnSentenceNotNegated = @"(?<!(?:\b(?:no|not|never|nor|without|cannot)\b|n't)[^.!?;]{0,60})\b";
    private const string RuSentenceNotNegated = @"(?<!(?:\b(?:не|ни|нет|без|нельзя)\b)[^.!?;]{0,60})\b";

    private static readonly Regex[] ForbiddenClaims =
    [
        // RU: одобрение, разрешение, официальный статус
        Claim($@"{NotNegated}одобрен(?:[оаы]|н(?:ый|ая|ое|ые|ого|ым))?\b"),
        Claim($@"{NotNegated}(?:разрешен|сертифицирован|авторизован|утвержден)\w*\s+{Gap}iracing"),
        Claim($@"iracing\s+{Gap}{NotNegated}(?:одобрил|одобряет|разрешил|разрешает|сертифицировал|поддерживает официально)"),
        Claim($@"{NotNegated}официальн\w*\s+(?:приложени|партнер|программ|инструмент)\w*"),
        Claim($@"{NotNegated}(?:разрешен\w*|легал\w*)\s+(?:в|для)\s+{Gap}(?:официальн|гонк|соревнован)"),
        // RU: бан, безопасность аккаунта, отсутствие риска
        Claim($@"{NotNegated}гарант\w*\s+(?:\S+\s+){{0,3}}?(?:бан|блокир|безопас|аккаунт|отсутстви)"),
        Claim($@"{NotNegated}(?:без|нет)\s+(?:\S+\s+)?(?:риска|угрозы)"),
        Claim($@"{NotNegated}(?:не|нельзя)\s+(?:\S+\s+)?(?:забан|заблокир)"),
        Claim($@"\bбан\w*\s+(?:\S+\s+)?(?:исключен|невозможен|не грозит|не будет)"),
        Claim($@"{NotNegated}(?:защит|защищ)\w*\s+{Gap}от\s+(?:\S+\s+)?(?:бан|блокировк)"),
        Claim($@"{NotNegated}безопас\w*\s+(?:\S+\s+)?для\s+(?:\S+\s+)?аккаунт"),
        Claim(@"(?:\bполностью|\bабсолютно|100\s*%)\s+безопас"),
        // RU (COMP-02M): «ApexHUD безопасен» — the short form is a predicate, so it is a claim on its own;
        // «безопасно использовать»; «аккаунт в безопасности»
        Claim($@"{NotNegated}безопас(?:ен|на|ны)\b"),
        Claim($@"{NotNegated}безопасно\s+(?:\S+\s+)?(?:использовать|пользоваться|запускать|применять)"),
        Claim($@"{RuSentenceNotNegated}аккаунт\w*\s+(?:\S+\s+){{0,2}}?в\s+(?:полной\s+)?безопасности"),
        // EN: approval, permission, official status
        Claim($@"{NotNegated}(?:approved|endorsed|sanctioned|certified|authori[sz]ed|whitelisted|allowed|permitted)\s+by\s+iracing"),
        Claim(@"\biracing[- ](?:approved|endorsed|sanctioned|certified|compliant)"),
        Claim($@"iracing\s+{Gap}{NotNegated}(?:approves|approved|endorses|endorsed|allows|permits|sanctions|sanctioned|certified)\b"),
        Claim($@"{NotNegated}officially\s+(?:\S+\s+)?(?:approved|supported|endorsed|sanctioned|licensed|allowed)"),
        Claim($@"{NotNegated}official\s+(?:iracing\s+)?(?:app|application|partner|tool)\b"),
        // EN (COMP-02M): «approved for use in iRacing», «allowed in official races»
        Claim($@"{NotNegated}(?:approved|endorsed|sanctioned|certified|authori[sz]ed|whitelisted|allowed|permitted|legal)\s+(?:for\s+(?:use\s+)?)?(?:in|with|on|for)\s+(?:\S+\s+)?(?:iracing|official\s+(?:races?|events?|series|competitions?))"),
        // EN: ban, account safety, no risk
        Claim(@"\bban[- ]?(?:proof|safe|free)\b"),
        Claim($@"{NotNegated}(?:no|zero|without)\s+(?:\S+\s+)?risk\b"),
        Claim(@"\b(?:can(?:no|')t|will\s+not|won't|never)\s+(?:\S+\s+){0,2}?banned"),
        Claim($@"{NotNegated}guarantee[sd]?\b\s*(?:\S+\s+){{0,3}}?(?:safe|ban|account|approv)"),
        Claim($@"{NotNegated}(?:protect|protects|protected|protection)\s+{Gap}(?:from|against)\s+(?:\S+\s+)?ban"),
        Claim($@"{NotNegated}(?:100\s*%|completely|totally|fully|perfectly)\s+safe"),
        Claim($@"{NotNegated}safe\s+(?:for|to\s+use\s+with)\s+(?:\S+\s+)?(?:account|iracing)"),
        // EN (COMP-02M): «your account is safe», «ApexHUD is safe»
        Claim($@"{EnSentenceNotNegated}accounts?\s+(?:is|are|stays|stay|remains|remain|will\s+(?:be|stay|remain))\s+(?:(?!not\b|never\b)\S+\s+)?safe\b"),
        Claim($@"{EnSentenceNotNegated}(?:apexhud|the\s+app|this\s+app|the\s+overlay|this\s+overlay)\s+is\s+(?:(?!not\b|never\b)\S+\s+)?safe\b"),
    ];

    private static Regex Claim(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Lower case, «ё» as «е», no markdown emphasis or code ticks, C# string concatenation joined, one space between words.</summary>
    private static string Normalize(string text)
    {
        text = Regex.Replace(text, "\"\\s*\\+\\s*\"", "");      // "... " + "..." in C# source
        text = Regex.Replace(text, @"\s*///?\s*", " ");          // comment markers at line starts
        text = text.Replace("**", "").Replace("`", "").Replace('ё', 'е').Replace('Ё', 'Е');
        text = Regex.Replace(text, @"\s+", " ");
        return text.ToLowerInvariant();
    }

    private static List<string> FindClaims(string text)
    {
        var normalized = Normalize(text);
        var found = new List<string>();
        foreach (var rx in ForbiddenClaims)
            foreach (Match m in rx.Matches(normalized))
            {
                int from = Math.Max(0, m.Index - 40);
                int to = Math.Min(normalized.Length, m.Index + m.Length + 40);
                found.Add($"«{m.Value}» in …{normalized[from..to]}… (pattern {rx})");
            }
        return found;
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "ApexHUD.sln")))
                return dir.FullName;
        throw new InvalidOperationException("ApexHUD.sln not found above " + AppContext.BaseDirectory);
    }

    private static string ReadRepoFile(string relative) =>
        File.ReadAllText(Path.Combine(RepoRoot(), relative.Replace('/', Path.DirectorySeparatorChar)));

    private static IEnumerable<string> AllComplianceStrings()
    {
        yield return ComplianceText.Ru.Title;
        yield return ComplianceText.Ru.Short;
        foreach (var p in ComplianceText.Ru.Paragraphs) yield return p;
        yield return ComplianceText.En.Title;
        yield return ComplianceText.En.Short;
        foreach (var p in ComplianceText.En.Paragraphs) yield return p;
    }

    // ---- the detector itself: it must catch the claims and pass the disclaimers ----

    [Theory]
    [InlineData("ApexHUD одобрен iRacing.")]
    [InlineData("Приложение официально одобрено.")]
    [InlineData("Программа разрешена iRacing для гонок.")]
    [InlineData("iRacing одобряет ApexHUD.")]
    [InlineData("Это официальное приложение iRacing.")]
    [InlineData("ApexHUD разрешён в официальных гонках.")]
    [InlineData("Гарантия отсутствия бана.")]
    [InlineData("Мы гарантируем безопасность аккаунта.")]
    [InlineData("Гарантированно безопасен.")]
    [InlineData("Пользуйтесь без риска бана.")]
    [InlineData("Риска нет: вас не забанят.")]
    [InlineData("Аккаунт не заблокируют.")]
    [InlineData("Бан исключён.")]
    [InlineData("Бана не будет.")]
    [InlineData("Защищает аккаунт от бана.")]
    [InlineData("Полностью безопасно для вашего аккаунта.")]
    [InlineData("100% безопасно.")]
    [InlineData("ApexHUD безопасен для аккаунта.")]
    [InlineData("ApexHUD is approved by iRacing.")]
    [InlineData("An iRacing-approved overlay.")]
    [InlineData("iRacing has approved this app.")]
    [InlineData("iRacing endorses ApexHUD.")]
    [InlineData("Officially supported by iRacing.")]
    [InlineData("The official iRacing app.")]
    [InlineData("Ban-proof overlay.")]
    [InlineData("Ban safe.")]
    [InlineData("There is no risk of a ban.")]
    [InlineData("You will never get banned.")]
    [InlineData("You can't be banned for using it.")]
    [InlineData("Guaranteed safe for your account.")]
    [InlineData("It protects you from a ban.")]
    [InlineData("100% safe.")]
    [InlineData("Completely safe to use with iRacing.")]
    // COMP-02M (remark of the COMP-03 review): the short forms and the account / "for use in" forms
    [InlineData("ApexHUD безопасен.")]
    [InlineData("Программа безопасна.")]
    [InlineData("Приложение безопасно использовать в гонках.")]
    [InlineData("Ваш аккаунт в безопасности.")]
    [InlineData("С ApexHUD ваш аккаунт iRacing в полной безопасности.")]
    [InlineData("Your account is safe.")]
    [InlineData("Your iRacing account will remain safe.")]
    [InlineData("Accounts stay perfectly safe.")]
    [InlineData("ApexHUD is safe.")]
    [InlineData("ApexHUD is approved for use in iRacing.")]
    [InlineData("Approved for iRacing.")]
    [InlineData("Allowed in official iRacing races.")]
    [InlineData("Permitted in official races.")]
    public void Detector_catches_approval_and_ban_claims(string claim)
    {
        Assert.NotEmpty(FindClaims(claim));
    }

    [Theory]
    [InlineData("ApexHUD не одобрен iRacing.")]
    [InlineData("iRacing не проверяет и не одобряет сторонние программы и не выдаёт им разрешений.")]
    [InlineData("Пассивное чтение снижает риск, но не устраняет его.")]
    [InlineData("Пользуйтесь ApexHUD на свой риск.")]
    [InlineData("ApexHUD не был одобрен iRacing.")]
    [InlineData("Это не гарантия безопасности аккаунта.")]
    [InlineData("Выбор разрешённых мониторов, официальная нумерация трассы.")]
    [InlineData("ApexHUD is not approved by iRacing.")]
    [InlineData("ApexHUD has not been approved by iRacing.")]
    [InlineData("iRacing does not review or endorse third-party software.")]
    [InlineData("Passive reading lowers the risk but does not remove it.")]
    [InlineData("There is no guarantee that your account is safe.")]
    [InlineData("It is not safe to assume your account is protected.")]
    [InlineData("Use ApexHUD at your own risk.")]
    // COMP-02M: negated forms of the new patterns, and words that only look alike
    [InlineData("ApexHUD не безопасен по определению: риск остаётся.")]
    [InlineData("Нет гарантии, что ваш аккаунт в безопасности.")]
    [InlineData("Никто не обещает, что аккаунт будет в безопасности.")]
    [InlineData("We cannot promise that your account is safe.")]
    [InlineData("No one can say that your account is safe.")]
    [InlineData("ApexHUD has not been approved for use in iRacing.")]
    [InlineData("ApexHUD is not approved for use in official races.")]
    [InlineData("Your account is not safe from a review by iRacing.")]
    [InlineData("Безопасность Rating, Safety Rating, iRating и SOF.")]
    [InlineData("Безопасные обновления: подпись проверяется.")]
    public void Detector_passes_disclaimers(string disclaimer)
    {
        Assert.Empty(FindClaims(disclaimer));
    }

    // ---- the real texts ----

    [Fact]
    public void Readme_has_no_approval_or_ban_claims()
    {
        var claims = FindClaims(ReadRepoFile("README.md"));
        Assert.True(claims.Count == 0, "README.md:\n" + string.Join("\n", claims));
    }

    [Fact]
    public void ComplianceText_source_has_no_approval_or_ban_claims()
    {
        var claims = FindClaims(ReadRepoFile("Core/RaceControl/ComplianceText.cs"));
        Assert.True(claims.Count == 0, "ComplianceText.cs:\n" + string.Join("\n", claims));
    }

    [Fact]
    public void ComplianceText_strings_have_no_approval_or_ban_claims()
    {
        var claims = AllComplianceStrings().SelectMany(FindClaims).ToList();
        Assert.True(claims.Count == 0, "ComplianceText:\n" + string.Join("\n", claims));
    }

    [Fact]
    public void Readme_has_section_on_passive_sdk_reading_and_residual_risk()
    {
        var readme = ReadRepoFile("README.md");
        Assert.Contains("## Правила iRacing и риск для аккаунта", readme);
        Assert.Contains("Пассивное чтение SDK", readme);
        Assert.Contains("только читает официальную shared memory iRacing SDK", readme);
        Assert.Contains("не отправляет в iRacing никаких команд", readme);
        Assert.Contains("Остаточный риск", readme);
        Assert.Contains("ApexHUD не одобрен iRacing", readme);
        Assert.Contains("снижает риск, но не устраняет его", readme);
        Assert.Contains("(docs/race-control/02-IRACING-COMPLIANCE.md)", readme);
    }

    [Fact]
    public void ComplianceText_states_passive_reading_and_residual_risk_in_ru_and_en()
    {
        string ru = string.Join(" ", ComplianceText.Ru.Paragraphs);
        string en = string.Join(" ", ComplianceText.En.Paragraphs);

        Assert.False(string.IsNullOrWhiteSpace(ComplianceText.Ru.Title));
        Assert.False(string.IsNullOrWhiteSpace(ComplianceText.En.Title));
        Assert.Contains("только читает", ComplianceText.Ru.Short);
        Assert.Contains("only reads", ComplianceText.En.Short);
        Assert.Equal(ComplianceText.Ru.Paragraphs.Count, ComplianceText.En.Paragraphs.Count);

        Assert.Contains("только читает официальную shared memory iRacing SDK", ru);
        Assert.Contains("не отправляет в iRacing никаких команд", ru);
        Assert.Contains("ApexHUD не одобрен iRacing", ru);
        Assert.Contains("снижает риск, но не устраняет его", ru);

        Assert.Contains("only reads the official iRacing SDK shared memory", en);
        Assert.Contains("sends no commands to iRacing", en);
        Assert.Contains("ApexHUD is not approved by iRacing", en);
        Assert.Contains("lowers the risk but does not remove it", en);
    }

    [Fact]
    public void ComplianceText_points_to_existing_source_document()
    {
        Assert.Equal("docs/race-control/02-IRACING-COMPLIANCE.md", ComplianceText.SourceDocument);
        Assert.True(File.Exists(Path.Combine(RepoRoot(), ComplianceText.SourceDocument.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Contains("Проверено " + ComplianceText.RulesReviewedOn, ReadRepoFile(ComplianceText.SourceDocument));
    }
}
