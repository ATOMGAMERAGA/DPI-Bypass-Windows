using System.Globalization;
using DpiBypass.Core.Network.SmartQueue;

namespace DpiBypass.Core.Network.Latency;

/// <content>The card while the smart queue is on, which is whenever the switch is.</content>
public sealed partial record LatencyHeadline
{
    /// <remarks>
    /// Before and after are both round trips measured while the line was full; the figure
    /// between them is the wait that was taken away. On a quiet line there is none, and
    /// the card says that instead of finding something to claim.
    /// </remarks>
    internal static LatencyHeadline FromQueue(SmartQueueView queue, DateTimeOffset now)
    {
        var saved = queue.SavedMs;
        var (state, word, sentence) = queue.State switch
        {
            SmartQueueState.Waiting when saved is not null => (LatencyHeadlineState.Active, "Hazır",
                "Hattın şu an sakin, bekleten bir şey yok. Yukarıdaki ölçüm hattın son dolduğu andan."),
            SmartQueueState.Waiting => (LatencyHeadlineState.Active, "Hazır",
                "Hattın şu an sakin, bekleten bir şey yok. Bir indirme ya da yükleme ping'i yükseltirse devreye girip düşürür."),
            SmartQueueState.Watching => (LatencyHeadlineState.Active, "İzliyor",
                "Hattın kullanılıyor ama ping yükselmedi. Bir şey yapmaya gerek yok."),
            SmartQueueState.Working when saved is not null => (LatencyHeadlineState.Active, "Ping'i düşük tutuyor",
                "Hattın dolu ama oyun ve görüşmeler beklemiyor. İndirme ve yüklemeler biraz yavaşlayabilir."),
            SmartQueueState.Working => (LatencyHeadlineState.Applying, "Devrede",
                "Hattın doldu. Büyük aktarımlar sıraya alınıyor, sonuç birkaç saniye içinde ölçülecek."),
            SmartQueueState.NotOurs => (LatencyHeadlineState.Unchanged, "Neden bu bilgisayar değil",
                "Ping yüksek ama bu bilgisayarın trafiğini azaltmak düşürmedi. Hattı evdeki başka bir cihaz dolduruyor ya da operatör yoğun olabilir."),
            _ => (LatencyHeadlineState.NeedsAttention, "Şu an çalışamıyor",
                "Ping ölçülemedi ya da ağ sürücüsü başlatılamadı. Bağlantına dokunulmadı; kendiliğinden yeniden denenecek."),
        };

        return new LatencyHeadline
        {
            State = state,
            Status = word,
            Before = queue.BusyBeforeMs is { } before ? Milliseconds(before) : NotMeasured,
            After = queue.BusyAfterMs is { } after ? Milliseconds(after) : NotMeasured,
            Gain = saved is { } gain ? $"{Milliseconds(gain)} azalma" : NotMeasured,
            ShowsReduction = saved is not null,
            Percent = PercentOf(saved, queue.BusyBeforeMs),
            Explanation = sentence,
            CurrentPing = queue.NowMs is { } current ? Milliseconds(current) : NotMeasured,
            TargetLine = queue.QuietMs is { } quiet
                ? $"Hat sakinken {Milliseconds(quiet)}. Bunu sunucunun uzaklığı belirler, hiçbir program düşüremez."
                : "Hat sakinken ölçülen ping henüz yok.",
            MeasuredAtLine = queue is { MeasuredAt: { } measured, BusyBeforeMs: not null }
                ? $"Önce ve sonra, hat doluyken ölçüldü · {Age(now - measured)}"
                : "Önce ve sonra, hat ilk dolduğunda ölçülecek.",
        };
    }
}
