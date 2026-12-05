using System.Collections.Generic;

namespace ApexHUD.Core.RaceControl;

/// <summary>
/// Оговорка о правилах iRacing и остаточном риске для аккаунта: строки для Hub (UI-05) и справки (UI-08).
/// Источник формулировок — docs/race-control/02-IRACING-COMPLIANCE.md §1 и §8. Тот же смысл изложен в README.md.
/// Тексты проверяет ComplianceTextTests: в них нет заявлений об одобрении и обещаний о бане.
/// </summary>
public static class ComplianceText
{
    /// <summary>Документ, из которого взяты формулировки.</summary>
    public const string SourceDocument = "docs/race-control/02-IRACING-COMPLIANCE.md";

    /// <summary>Дата последней сверки с правилами iRacing (шапка документа 02).</summary>
    public const string RulesReviewedOn = "2026-12-05";

    /// <summary>Русский текст (язык интерфейса Hub).</summary>
    public static class Ru
    {
        public const string Title = "Правила iRacing и риск для аккаунта";

        /// <summary>Одна строка для Hub.</summary>
        public const string Short =
            "ApexHUD только читает данные iRacing SDK и ничего не отправляет в симулятор. " +
            "iRacing не одобряет сторонние программы, поэтому риск для аккаунта остаётся.";

        /// <summary>Полный текст для окна «О программе» и справки.</summary>
        public static IReadOnlyList<string> Paragraphs { get; } =
        [
            "ApexHUD — отдельная программа. Она только читает официальную shared memory iRacing SDK. " +
            "Она не внедряется в процесс симулятора, не читает и не меняет его память, файлы и настройки, " +
            "не перехватывает сетевой трафик и не отправляет в iRacing никаких команд.",

            "Записи и история гонок хранятся только на этом компьютере. По сети ApexHUD обращается только к GitHub " +
            "за проверкой обновлений и данные гонок туда не передаёт.",

            "ApexHUD не одобрен iRacing. iRacing не проверяет и не одобряет сторонние программы и не выдаёт им разрешений. " +
            "Отдельного исключения для приложений SDK в пользовательском соглашении iRacing нет, " +
            "а закрыть аккаунт iRacing может по своему усмотрению.",

            "Пассивное чтение снижает риск, но не устраняет его. Правила iRacing могут измениться. " +
            "Пользуйтесь ApexHUD для личных некоммерческих целей и на свой риск.",

            "Если симулятор не запускается при работающих оверлеях, закройте ApexHUD.",
        ];
    }

    /// <summary>English text, same meaning as <see cref="Ru"/>.</summary>
    public static class En
    {
        public const string Title = "iRacing rules and account risk";

        /// <summary>One line for the Hub.</summary>
        public const string Short =
            "ApexHUD only reads iRacing SDK data and sends nothing to the simulator. " +
            "iRacing does not endorse third-party software, so some risk to your account remains.";

        /// <summary>Full text for the About window and help.</summary>
        public static IReadOnlyList<string> Paragraphs { get; } =
        [
            "ApexHUD is a separate program. It only reads the official iRacing SDK shared memory. " +
            "It does not inject into the simulator process, does not read or modify its memory, files or settings, " +
            "does not intercept network traffic and sends no commands to iRacing.",

            "Recordings and race history stay on this computer. The only network access is the update check on GitHub, " +
            "and no race data is sent there.",

            "ApexHUD is not approved by iRacing. iRacing does not review or endorse third-party software and does not grant it permission. " +
            "The iRacing user agreement has no separate exception for SDK applications, " +
            "and iRacing may close an account at its own discretion.",

            "Passive reading lowers the risk but does not remove it. iRacing rules may change. " +
            "Use ApexHUD for personal non-commercial purposes and at your own risk.",

            "If the simulator fails to start while overlays are running, close ApexHUD.",
        ];
    }
}
