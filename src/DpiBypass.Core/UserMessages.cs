using System.ComponentModel;
using System.Net.Sockets;
using DpiBypass.Core.Interop;
using DpiBypass.Core.Network;

namespace DpiBypass.Core;

/// <summary>
/// Turns what went wrong inside into something a person can read and act on.
/// </summary>
/// <remarks>
/// Failures cross the process boundary as bare codes, on purpose, and Windows describes
/// its own in the vocabulary of whoever wrote the API. Both used to reach the window as
/// they were. Every place that shows a failure to the user goes through here; the log
/// keeps the original.
/// </remarks>
public static class UserMessages
{
    public const string PermissionDeclined =
        "Yönetici izni verilmedi. Koruma için bu izin gerekli; yeniden denediğinde çıkan pencerede \"Evet\"i seç.";

    private const string EngineSilent =
        "Koruma motoru yanıt vermedi. Yeniden dene; sürerse bilgisayarı yeniden başlat.";

    private const string Unknown =
        "Beklenmeyen bir sorun oluştu. Yeniden dene; sürerse Günlük sayfasından rapor alabilirsin.";

    public static string For(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            AggregateException { InnerException: { } inner } => For(inner),
            OperationCanceledException => "İşlem iptal edildi.",
            Win32Exception { NativeErrorCode: 1223 } => PermissionDeclined,
            WinDivertException driver => ForDriver(driver.NativeErrorCode),
            DllNotFoundException or EntryPointNotFoundException or BadImageFormatException => ForDriver(2),
            SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.HostUnreachable
                or SocketError.NetworkDown } => InternetCheck.NoNetworkTitle + ". " + InternetCheck.NoNetworkDetail,
            TimeoutException => ForCode(exception.Message) ?? EngineSilent,
            UnauthorizedAccessException => "Windows bu işleme izin vermedi.",
            _ => ForText(exception.Message),
        };
    }

    /// <summary>
    /// A sentence written for the user passes through; a code or a foreign one does not.
    /// </summary>
    public static string ForText(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return Unknown;
        return ForCode(message) ?? (LooksLikeCode(message) || !LooksTurkish(message) ? Unknown : message);
    }

    /// <summary>
    /// Why the packet driver would not open. The usual reasons have a remedy each, and none
    /// of them is found by trying again.
    /// </summary>
    internal static string ForDriver(int error) => error switch
    {
        2 or 3 => "Paket sürücüsünün dosyaları eksik. Virüsten koruma programı silmiş olabilir; uygulamayı yeniden kur.",
        5 => "Windows, paket sürücüsünün açılmasına izin vermedi. Bilgisayarı yeniden başlatıp yeniden dene.",
        577 => "Windows, paket sürücüsünün imzasını kabul etmedi. Bir güvenlik programı engelliyor olabilir.",
        1275 => "Paket sürücüsü bu bilgisayarda engelleniyor. Virüsten koruma programında ya da oyunun hile korumasında izin vermen gerekebilir.",
        1058 or 1060 or 1072 or 1753 => "Windows'un ağ filtreleme hizmeti çalışmıyor. Bilgisayarı yeniden başlatıp yeniden dene.",
        _ => $"Paket sürücüsü açılamadı (hata {error}). Bilgisayarı yeniden başlatıp yeniden dene.",
    };

    internal static string? ForCode(string code) => code switch
    {
        "PERMISSION_DECLINED" => PermissionDeclined,
        "HELPER_START_FAILED" or "HELPER_START_TIMEOUT" or "HELPER_STOPPED" or "HELPER_IDENTITY_MISMATCH"
            or "ENGINE_ALREADY_OWNED" or "ENGINE_UNAVAILABLE" => EngineSilent,
        "HELPER_BUSY" => "Uygulama şu anda başka bir işle meşgul. Birkaç saniye sonra yeniden dene.",
        "REQUEST_CANCELLED" => "İşlem iptal edildi.",
        "ACCESS_DENIED" => "Windows bu işleme izin vermedi.",
        "DNS_RECOVERY_UNAVAILABLE" =>
            "DNS'i güvenle değiştirmek için gereken dosya bulunamadı. Uygulamayı yeniden kurmak sorunu çözer.",
        "APP_PATH_UNAVAILABLE" => "Uygulamanın dosyaları bulunamadı. Uygulamayı yeniden kurmak sorunu çözer.",
        "SETTINGS_SAVE_FAILED" => "Ayarlar kaydedilemedi. Yeniden dene.",
        _ => null,
    };

    private static bool LooksLikeCode(string text)
        => text.All(character => char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character) || character == '_');

    /// <summary>
    /// Everything this app writes for people is Turkish and says so with its letters;
    /// what the framework or Windows writes in English does not.
    /// </summary>
    private static bool LooksTurkish(string text) => text.IndexOfAny(['ı', 'ş', 'ğ', 'ç', 'ö', 'ü', 'İ', 'Ş', 'Ğ', 'Ç', 'Ö', 'Ü']) >= 0;
}
