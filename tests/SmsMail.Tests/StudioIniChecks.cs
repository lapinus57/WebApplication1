using Client.SmsMail.Services;

static class StudioIniChecks
{
    public static int Run()
    {
        int count = 0;
        void Check(bool result, string name) { if (!result) throw new Exception(name); count++; }
        var ini = "[Options]\r\nSystemDB=c:\\Studiov2000\\config\\system.mdw\r\n[StudioV]\r\nUserCurrent=sec\r\nNumPat=1\r\n[MAJ]\r\nPremierDémarrage=1\r\n[Echange]\r\nNumPat=39475\r\nNumConsult=411156\r\n";
        Check(StudioIni.OpenPatient(ini) == 39475, "NumPat read from the [Echange] section only");
        Check(StudioIni.OpenPatient("[Echange]\nNumConsult=1\n") == null && StudioIni.OpenPatient("[Echange]\nNumPat=\n") == null && StudioIni.OpenPatient("") == null,
            "No patient: nothing to open");
        Check(StudioIni.OpenConsultation(ini) == 411156, "NumConsult read");
        Check(StudioIni.NewConsultation(411157, 411156) == (true, 411157), "Higher consultation number: a consultation was created");
        Check(StudioIni.ConsultationDate("REFRACTION de Monsieur TEMPORALE Sergio , 63 Ans  -  du lundi 13 octobre 2025") == new DateTime(2025, 10, 13)
            && StudioIni.ConsultationDate("COURRIER de Madame X , 8 Ans - du lundi 1er décembre 2025") == new DateTime(2025, 12, 1)
            && StudioIni.ConsultationDate("ORTHOPTIE de Monsieur Y - du dimanche 30 novembre 2026") == new DateTime(2026, 11, 30),
            "Consultation date read from the tab title");
        Check(StudioIni.ConsultationDate("StudioVision - [Fiche PATIENTS - 30/11/2026 - 06:59]") == null && StudioIni.ConsultationDate("du 13 octobre") == null,
            "Main title (current time) is not a consultation date");
        Check(StudioIni.NewConsultation(400000, 411156) == (false, 411156), "Older dossier reopened: no new consultation");
        Check(StudioIni.NewConsultation(411156, 0) == (false, 411156), "First number seen on this post: remembered, not taken as new");
        Check(StudioIni.DossierOpen("[RM] - StudioVision") == false && StudioIni.DossierOpen("StudioVision") == false, "Title without dossier");
        Check(StudioIni.DossierOpen("[XY] - StudioVision - [Fiche PATIENTS - 01/12/2026 - 09:00]") == true
            && StudioIni.DossierOpen("[RM] - StudioVision - [Agenda]") == false, "Only « Fiche PATIENTS » counts, whatever the initials");
        Check(StudioIni.DossierOpen("EyeChat") == null, "Other window: not StudioV");
        Check(StudioIni.DossierOpen("[RM] - StudioVision - [Fiche PATIENTS   -   27/11/2026   -   18:11]") == true
            && StudioIni.FicheDate("[RM] - StudioVision - [Fiche PATIENTS   -   27/11/2026   -   18:11]") == new DateTime(2026, 11, 27, 18, 11, 0)
            && StudioIni.FicheDate("[RM] - StudioVision") == null, "Date and time of the opened fiche read from the StudioV title");
        var path = Path.Combine(Path.GetTempPath(), "studiov-" + Guid.NewGuid().ToString("N") + ".ini");
        File.WriteAllBytes(path, System.Text.Encoding.Latin1.GetBytes(ini));
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Check(StudioIni.OpenPatient(StudioIni.Read(path)) == 39475, "Read while StudioV keeps the file open");
        File.Delete(path);
        return count;
    }
}
