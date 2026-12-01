using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using EyeChat.Telemetry;
using Microsoft.AspNetCore.SignalR.Client;

namespace Client.Services
{
    /// <summary>
    /// Télémétrie anonyme du poste : erreurs, temps de réponse, décisions automatiques et fonctions utilisées. Rien qui
    /// désigne un patient (textes nettoyés par <see cref="TelemetryScrub"/>). Gardée en mémoire et envoyée au serveur du
    /// cabinet toutes les minutes (page Diagnostic de l'administration) ; perdue sans gêne si le serveur est injoignable.
    /// </summary>
    public static class Telemetry
    {
        private const int MaxQueued = 1000;
        private static readonly ConcurrentQueue<TelemetryEvent> Queue = new();
        private static Timer? _timer;
        private static int _flushing;

        public static void Usage(string name, string detail = "") => Add(TelemetryKinds.Usage, name, detail, null);
        public static void Decision(string name, string detail) => Add(TelemetryKinds.Decision, name, detail, null);
        public static void Timing(string name, TimeSpan duration, string detail = "") => Add(TelemetryKinds.Timing, name, detail, duration.TotalMilliseconds);
        public static void Error(string name, Exception ex) => Add(TelemetryKinds.Error, name, TelemetryScrub.Error(ex), null);
        public static void Error(string name, string detail) => Add(TelemetryKinds.Error, name, detail, null);

        /// <summary>Mesure une durée : <c>using (Telemetry.Measure("fiche.creation")) { … }</c>.</summary>
        public static Measurement Measure(string name) => new(name);

        public readonly struct Measurement : IDisposable
        {
            private readonly string _name;
            private readonly long _start;
            public Measurement(string name) { _name = name; _start = Stopwatch.GetTimestamp(); }
            public void Dispose() => Timing(_name, Stopwatch.GetElapsedTime(_start));
        }

        private static void Add(string kind, string name, string detail, double? ms)
        {
            try
            {
                if (Queue.Count >= MaxQueued) Queue.TryDequeue(out _);
                Queue.Enqueue(new TelemetryEvent { Kind = kind, Name = TelemetryScrub.Clean(name, 80), Detail = TelemetryScrub.Clean(detail), DurationMs = ms, Utc = DateTime.UtcNow });
                _timer ??= new Timer(_ => _ = FlushAsync(), null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));
            }
            catch (Exception) { } // le diagnostic ne doit jamais gêner le poste
        }

        /// <summary>Envoie ce qui attend au serveur (par lots) ; en cas d'échec, les événements restent pour le prochain essai.</summary>
        public static async Task FlushAsync()
        {
            if (Interlocked.Exchange(ref _flushing, 1) == 1) return;
            try
            {
                HubConnection connection;
                try { connection = App.ChatService.GetSmsMailHistoryConnection(); }
                catch (Exception) { return; } // pas connecté : on réessaiera
                while (!Queue.IsEmpty)
                {
                    var batch = new List<TelemetryEvent>();
                    while (batch.Count < 200 && Queue.TryDequeue(out var e)) batch.Add(e);
                    try { await connection.InvokeAsync("ReportTelemetry", SignalRService.CurrentVersion(), batch); }
                    catch (Exception)
                    {
                        // Serveur indisponible ou ancien (sans télémétrie) : on garde les événements, dans la limite prévue.
                        foreach (var e in batch) if (Queue.Count < MaxQueued) Queue.Enqueue(e);
                        return;
                    }
                }
            }
            finally { Interlocked.Exchange(ref _flushing, 0); }
        }
    }
}
