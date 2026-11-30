using Microsoft.AspNetCore.SignalR;

namespace ChatServeur
{
    /// <summary>
    /// Le hub garde en mémoire, dans des dictionnaires partagés, qui est connecté, sur quel poste
    /// et dans quels groupes. SignalR traite les appels de plusieurs postes en parallèle, et ces
    /// dictionnaires ne le supportent pas : connexions simultanées, utilisateurs « fantômes »,
    /// exceptions aléatoires. Ce filtre fait passer un par un les appels qui touchent cet état.
    /// Les lectures qui ne vont qu'en base restent parallèles. Une méthode qui n'est pas listée
    /// ici est protégée par défaut.
    /// </summary>
    public sealed class ChatHubStateFilter : IHubFilter
    {
        internal static readonly SemaphoreSlim Gate = new(1, 1);

        private static readonly HashSet<string> DatabaseOnlyMethods = new(StringComparer.Ordinal)
        {
            nameof(ChatHub.GetIdleRoomTimeoutSeconds),
            nameof(ChatHub.GetTodayMessages),
            nameof(ChatHub.GetMessagesForDate),
            nameof(ChatHub.GetAvailableAvatars),
            nameof(ChatHub.GetUserSettings),
            nameof(ChatHub.GetMissingUserSettings),
            nameof(ChatHub.GetExamOptions),
            nameof(ChatHub.GetRooms),
            nameof(ChatHub.GetReminder),
            nameof(ChatHub.GetAppointmentSearchConfig),
            nameof(ChatHub.GetPatients),
            nameof(ChatHub.GetArchivedPatients),
            nameof(ChatHub.GetPatientLogs),
            // N'utilise pas l'état partagé ; attend 1 s après un échec sans bloquer les autres postes.
            nameof(ChatHub.VerifyApplicationPassword),
        };

        internal static bool IsDatabaseOnly(string methodName) => DatabaseOnlyMethods.Contains(methodName);

        /// <summary>
        /// Lectures longues (agenda Access, familles, post-it du jour) qui ont leurs propres protections : elles ne prennent le
        /// verrou commun qu'un instant, pour savoir quel poste appelle. Une fiche famille qui lit 3 ans d'agenda ne bloque plus
        /// les recherches, les post-it et le chat des autres postes.
        /// </summary>
        private static readonly HashSet<string> SlowExternalMethods = new(StringComparer.Ordinal)
        {
            nameof(ChatHub.FamilyCardSearch),
            nameof(ChatHub.FamilyCardGet),
            nameof(ChatHub.DayPostItGet),
            nameof(ChatHub.DayPostItSave),
            nameof(ChatHub.DayPostItDetach),
            nameof(ChatHub.DayPostItSaveLine),
            nameof(ChatHub.DayPostItRemovePatient),
            nameof(ChatHub.DayPostItTodayPatients),
            nameof(ChatHub.DayPostItAddPerson),
            nameof(ChatHub.DayPostItCheckFixed),
            nameof(ChatHub.SmsMailAgendaDay),
            nameof(ChatHub.SmsMailAgendaRange),
            nameof(ChatHub.SmsMailAgendaHistory),
            nameof(ChatHub.SmsMailAgendaPostIts),
            nameof(ChatHub.SmsMailFamilies),
            nameof(ChatHub.SmsMailBalance),
        };

        internal static bool IsSlowExternal(string methodName) => SlowExternalMethods.Contains(methodName);

        public async ValueTask<object?> InvokeMethodAsync(
            HubInvocationContext invocationContext,
            Func<HubInvocationContext, ValueTask<object?>> next)
        {
            if (invocationContext.Hub is not ChatHub || IsDatabaseOnly(invocationContext.HubMethodName))
                return await next(invocationContext);

            if (IsSlowExternal(invocationContext.HubMethodName))
            {
                await Gate.WaitAsync();
                try { ChatHub.RememberCaller(invocationContext.Context); }
                finally { Gate.Release(); }
                try { return await next(invocationContext); }
                finally { ChatHub.ForgetCaller(invocationContext.Context); }
            }

            await Gate.WaitAsync();
            try
            {
                return await next(invocationContext);
            }
            finally
            {
                Gate.Release();
            }
        }

        public async Task OnDisconnectedAsync(
            HubLifetimeContext context,
            Exception? exception,
            Func<HubLifetimeContext, Exception?, Task> next)
        {
            if (context.Hub is not ChatHub)
            {
                await next(context, exception);
                return;
            }

            await Gate.WaitAsync();
            try
            {
                await next(context, exception);
            }
            finally
            {
                Gate.Release();
            }
        }
    }
}
