using System.Collections.Generic;

namespace ChatServeur
{
    public sealed class DeploymentConfiguration
    {
        public int FormatVersion { get; set; } = 1;
        public List<UserInfo> Users { get; set; } = new();
        public Dictionary<string, string> UserSettings { get; set; } = new();
        public List<DeploymentWorkstation> Workstations { get; set; } = new();
        public List<ExamOption> Exams { get; set; } = new();
        public List<string> Rooms { get; set; } = new();
    }

    public sealed class DeploymentWorkstation
    {
        public string Name { get; set; } = string.Empty;
        public string ShiftF9Exam { get; set; } = string.Empty;
        public string CtrlF9Exam { get; set; } = string.Empty;
        public string ShiftF10Exam { get; set; } = string.Empty;
        public string CtrlF10Exam { get; set; } = string.Empty;
        public string ShiftF11Exam { get; set; } = string.Empty;
        public string CtrlF11Exam { get; set; } = string.Empty;
        public string ShiftF12Exam { get; set; } = string.Empty;
        public string CtrlF12Exam { get; set; } = string.Empty;
        /// <summary>Ce poste reçoit les messages du Secrétariat, quel que soit l'utilisateur connecté.</summary>
        public bool Secretariat { get; set; }
        /// <summary>Post-it du jour : "" réglé sur le poste, "off", "edit" (saisie), "read" (lecture seule).</summary>
        public string DayPostIt { get; set; } = string.Empty;
        /// <summary>Raccourcis clavier : "" réglés sur le poste, "on", "off".</summary>
        public string HotKeys { get; set; } = string.Empty;
    }
}
