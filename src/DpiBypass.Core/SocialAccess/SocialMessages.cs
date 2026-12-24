namespace DpiBypass.Core.SocialAccess;

/// <summary>What an experiment is doing, for the person it asks to look at their screen.</summary>
public static class SocialMessages
{
    public static string Describe(
        ExperimentState state,
        IReadOnlyList<(string Id, string Status, string Reason)> eligibility,
        bool enabled = true)
    {
        if (!enabled && state.ResourceDisposition == ResourceDisposition.NONE) return "Kapalı. Kullanmak için yukarıdan aç.";

        return state.Phase switch
        {
            ExperimentPhase.DISABLED or ExperimentPhase.IDLE => "Hazır. İçeriğin bağlantısını yapıştırıp \"Başlat\"a bas.",
            ExperimentPhase.BASELINING or ExperimentPhase.SELECTING => "Şu anki durum kontrol ediliyor…",
            ExperimentPhase.PREPARING or ExperimentPhase.APPLYING => $"Deneniyor: {state.Message}",
            ExperimentPhase.PROBING or ExperimentPhase.AUTO_EVALUATING => "İçeriğin açılıp açılmadığına bakılıyor…",
            ExperimentPhase.WAITING_FOR_USER => "İçeriği şimdi yeniden aç. Açıldı mı?",
            ExperimentPhase.CANCELLING or ExperimentPhase.ROLLING_BACK => "Deneme geri alınıyor…",
            ExperimentPhase.RECOVERY_REQUIRED =>
                "Deneme geri alınamadı. \"Durdur ve geri al\"a yeniden bas; olmazsa Durum sayfasından korumayı kapatıp aç.",
            ExperimentPhase.PAUSED => state.PauseReason switch
            {
                "USER_ACTION_REQUIRED" => "Test sekmesindeki videoyu oynat, sonra \"Oynattım, devam et\"e bas.",
                "BUDGET_LIMIT" => "Bu turda denenebilecek kadar yöntem denendi. Kalanlarla devam edebilirsin.",
                "COOLDOWN" => "Site çok sık deneme yapıldığını söyledi. Birkaç dakika bekleyip yeniden dene.",
                "USER_UNABLE_TO_TEST" => "Deneme geri alındı. Bakabileceğin zaman devam et.",
                "USER_INACTIVE" => "Uzun süre yanıt gelmediği için deneme geri alındı.",
                _ => "Önceki deneme geri alındı. Yeniden başlatabilirsin.",
            },
            ExperimentPhase.FINISHED => state.FinishReason switch
            {
                FinishReason.RESOLVED_USER_REPORTED or FinishReason.RESOLVED_AUTO_OBSERVED =>
                    "Açıldı. Bu yöntem, sen \"Durdur ve geri al\" diyene ya da pencereyi kapatana kadar kullanılır.",
                FinishReason.PARTIAL_ACCEPTED => "Böyle kaldı. Pencereyi kapatınca eski yönteme dönülür.",
                FinishReason.ALREADY_ACCESSIBLE => "İçerik zaten açılıyor. Denenecek bir şey yok.",
                FinishReason.CANDIDATES_EXHAUSTED => "Bütün yöntemler denendi, hiçbiri açmadı. Sorun bağlantından kaynaklanmıyor olabilir.",
                FinishReason.AUTO_INCONCLUSIVE or FinishReason.AUTO_UNAVAILABLE =>
                    "Uygulama sonucu kendisi göremedi. \"Kendim kontrol edeceğim\"e basıp yöntemleri birlikte deneyebiliriz.",
                FinishReason.CANCELLED => "Durduruldu. Her şey önceki hâline döndü.",
                _ => NothingFits(eligibility),
            },
            _ => state.Message,
        };
    }

    private static string NothingFits(IReadOnlyList<(string Id, string Status, string Reason)> eligibility)
    {
        bool Because(string reason) => eligibility.Any(one => one.Reason == reason);

        if (Because("ENGINE_NOT_RUNNING")) return "Koruma kapalı. Önce Durum sayfasından korumayı aç, sonra yeniden dene.";
        if (Because("SERVER_REQUIREMENT_NOT_A_NETWORK_EXPERIMENT"))
            return "Bu doğrulamayı sitenin kendisi istiyor. Bağlantı ayarları bunu değiştiremez.";
        if (Because("TARGET_OUTSIDE_CURRENT_ENGINE_SCOPE"))
            return "Bu site şu anda korunmuyor. \"Neler korunsun\" sayfasından kapsamı genişletip yeniden dene.";
        return Because("EXISTING_ENGINE_SCOPE_NOT_ACCEPTED")
            ? "Denenecek bir şey seçilmedi. \"Aşma yöntemini değiştirmeyi dene\"yi ya da tarayıcıyı aç."
            : "Bu seçimlerle denenebilecek bir yöntem yok.";
    }
}
