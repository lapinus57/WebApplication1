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

        /// <summary>Action du poste avec son résultat : comptée par minute (réussies, en échec, durée moyenne), pas une ligne par action.</summary>
        public static void Action(string name, bool ok, TimeSpan? duration = null)
        {
            try
            {
                var counter = Actions.GetOrAdd((name, ok), _ => new ActionCounter());
                lock (counter) { counter.Count++; counter.TotalMs += duration?.TotalMilliseconds ?? 0; counter.Timed += duration.HasValue ? 1 : 0; }
                _timer ??= new Timer(_ => _ = FlushAsync(), null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));
            }
            catch (Exception) { }
        }

        /// <summary>
        /// Suivi d'une action : <c>using var action = Telemetry.Begin("fiche.creation"); … action.Ok();</c>. Sans <c>Ok()</c> (exception,
        /// échec), elle est comptée en échec ; <c>Cancel()</c> pour une action abandonnée par l'utilisateur (non comptée).
        /// </summary>
        public static ActionScope Begin(string name) => new(name);

        public sealed class ActionScope : IDisposable
        {
            private readonly string _name;
            private readonly long _start = Stopwatch.GetTimestamp();
            private int _state; // 0 en cours, 1 réussie, 2 abandonnée, 3 terminée
            internal ActionScope(string name) => _name = name;
            public void Ok() { if (_state == 0) _state = 1; }
            public void Cancel() { if (_state == 0) _state = 2; }
            public void Dispose()
            {
                var state = _state;
                _state = 3;
                if (state == 3 || state == 2) return;
                Action(_name, state == 1, Stopwatch.GetElapsedTime(_start));
            }
        }

        private sealed class ActionCounter { public int Count; public int Timed; public double TotalMs; }
        private static readonly ConcurrentDictionary<(string Name, bool Ok), ActionCounter> Actions = new();

        /// <summary>Actions comptées depuis le dernier envoi, ajoutées à la file (une ligne par action et résultat).</summary>
        private static void MoveActionsToQueue()
        {
            foreach (var key in Actions.Keys)
            {
                if (!Actions.TryRemove(key, out var counter)) continue;
                int count, timed; double total;
                lock (counter) { count = counter.Count; timed = counter.Timed; total = counter.TotalMs; }
                if (count == 0) continue;
                if (Queue.Count >= MaxQueued) Queue.TryDequeue(out _);
                Queue.Enqueue(new TelemetryEvent
                {
                    Kind = TelemetryKinds.Action, Name = TelemetryScrub.Clean(key.Name, 80), Detail = key.Ok ? TelemetryKinds.Ok : TelemetryKinds.Failed,
                    Count = count, DurationMs = timed > 0 ? total / timed : null, Utc = DateTime.UtcNow,
                });
            }
        }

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
                MoveActionsToQueue();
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
