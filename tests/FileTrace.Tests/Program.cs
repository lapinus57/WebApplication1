// Vérifie l'outil tools/FileTrace : photo d'un dossier, comparaison avant/après, différences texte. Dossier temporaire.
using System.Text;
using FileTrace;

int checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception("ÉCHEC : " + message);
    checks++;
}

var root = Path.Combine(Path.GetTempPath(), "FileTraceTests_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(root, "svprog"));
Directory.CreateDirectory(Path.Combine(root, "sauvegarde studiovision"));
try
{
    string P(params string[] parts) => Path.Combine(new[] { root }.Concat(parts).ToArray());
    File.WriteAllText(P("STUDIOV.INI"), "[StudioV]\r\nUserCurrent=sec\r\nNumPat=1\r\n[Echange]\r\nNumPat=39475\r\n", Encoding.Latin1);
    File.WriteAllText(P("svprog", "Chat.ini"), "[Chat]\r\nPoste=1\r\n");
    File.WriteAllText(P("svprog", "rewrite.txt"), "même contenu");
    File.WriteAllText(P("svprog", "delete.txt"), "à supprimer");
    File.WriteAllBytes(P("svprog", "data.bin"), new byte[] { 1, 2, 0, 3 });
    File.WriteAllText(P("PUBLIC.MDB"), "base");
    File.WriteAllText(P("sauvegarde studiovision", "copie.txt"), "x");

    var options = new SnapshotOptions
    {
        Roots = { root },
        Exclusions = PathFilter.Split("*.mdb; *.ldb\nsauvegarde studiovision"),
    };

    // 1. Photo : exclusions par nom de fichier et par dossier.
    var before = Snapshot.Take(options);
    Check(before.Files.Count == 5, $"5 fichiers photographiés (MDB et dossier de sauvegarde exclus), trouvé {before.Files.Count}");
    Check(!before.Files.Keys.Any(k => k.EndsWith(".MDB", StringComparison.OrdinalIgnoreCase)), "*.mdb exclu sans tenir compte de la casse");
    Check(before.Files[P("STUDIOV.INI")].Text!.Contains("NumPat=39475"), "Texte du .ini gardé en mémoire");
    Check(before.Files[P("svprog", "data.bin")].Text == null && before.Files[P("svprog", "data.bin")].Hash != null, "Fichier binaire : empreinte sans texte");

    // 2. Action simulée.
    var live = new LiveWatcher(options);
    File.WriteAllText(P("STUDIOV.INI"), "[StudioV]\r\nUserCurrent=dr\r\nNumPat=1\r\n[Echange]\r\nNumPat=39476\r\nNumConsult=411157\r\n", Encoding.Latin1);
    File.WriteAllText(P("svprog", "rewrite.txt"), "même contenu");
    File.SetLastWriteTimeUtc(P("svprog", "rewrite.txt"), DateTime.UtcNow.AddMinutes(1));
    File.Delete(P("svprog", "delete.txt"));
    File.WriteAllText(P("svprog", "nouveau.txt"), "créé");
    File.WriteAllText(P("svprog", "temp.tmp"), "temporaire");
    File.Delete(P("svprog", "temp.tmp"));
    var bin = P("svprog", "data.bin");
    var stamp = File.GetLastWriteTimeUtc(bin);
    File.WriteAllBytes(bin, new byte[] { 1, 2, 0, 4 });
    File.SetLastWriteTimeUtc(bin, stamp);
    File.WriteAllText(P("PUBLIC.MDB"), "base modifiée");
    File.WriteAllText(P("sauvegarde studiovision", "copie.txt"), "y");
    Thread.Sleep(500);
    var events = live.Stop();

    // 3. Comparaison (empreintes relues : data.bin garde taille et date, donc AlwaysRehash).
    options.AlwaysRehash = true;
    var after = Snapshot.Take(options, before);
    var changes = SnapshotComparer.Compare(before, after, events);
    FileChange Of(string name) => changes.Single(c => Path.GetFileName(c.Path) == name);
    Check(Of("STUDIOV.INI").Kind == ChangeKind.Modifie, "STUDIOV.INI modifié");
    Check(Of("rewrite.txt").Kind == ChangeKind.DateSeulement, "Réécriture identique : date seulement");
    Check(Of("delete.txt").Kind == ChangeKind.Supprime, "Fichier supprimé");
    Check(Of("nouveau.txt").Kind == ChangeKind.Ajoute, "Fichier ajouté");
    Check(Of("data.bin").Kind == ChangeKind.ContenuSeulement, "Même taille et même date mais contenu différent");
    Check(!changes.Any(c => Path.GetFileName(c.Path) == "Chat.ini"), "Fichier inchangé non signalé");
    Check(!changes.Any(c => c.Path.EndsWith(".MDB", StringComparison.OrdinalIgnoreCase) || c.Path.Contains("sauvegarde")), "Exclusions respectées dans la comparaison");
    if (events.Count > 0)
    {
        // FileSystemWatcher dépend du système : vérifié seulement s'il a remonté des événements.
        Check(changes.Any(c => c.Kind == ChangeKind.Temporaire && Path.GetFileName(c.Path) == "temp.tmp"), "Fichier créé puis supprimé signalé comme temporaire");
        Check(!events.Any(e => e.Path.EndsWith(".MDB", StringComparison.OrdinalIgnoreCase) || e.Path.Contains("sauvegarde")), "Surveillance en direct : exclusions respectées");
    }

    // 4. Détail : clés .ini et lignes changées.
    var detail = Report.Detail(Of("STUDIOV.INI"));
    Check(detail.Contains("~ [StudioV] UserCurrent : sec → dr"), "Clé .ini modifiée");
    Check(detail.Contains("~ [Echange] NumPat : 39475 → 39476"), "Clé .ini modifiée dans la bonne section");
    Check(detail.Contains("+ [Echange] NumConsult = 411157"), "Clé .ini ajoutée");
    Check(detail.Contains("-     2 | UserCurrent=sec") && detail.Contains("+     2 | UserCurrent=dr"), "Lignes retirée et ajoutée affichées avec leur numéro");
    var report = Report.Build(new[] { new ActionResult { Name = "Test", Changes = changes, Events = events } }, withDetails: true);
    Check(report.Contains("Action : Test") && report.Contains("Supprimé (1)") && report.Contains("Ajouté (1)"), "Rapport groupé par type de changement");

    // 5. Réutilisation des empreintes sans relecture quand taille et date sont identiques.
    options.AlwaysRehash = false;
    var again = Snapshot.Take(options, after);
    Check(SnapshotComparer.Compare(after, again).Count == 0, "Aucune différence entre deux photos successives sans action");
    Check(ReferenceEquals(again.Files[P("svprog", "Chat.ini")].Text, after.Files[P("svprog", "Chat.ini")].Text), "Fichier inchangé repris de la photo précédente");

    // 6. Temps réel : modification puis retour à l'état d'origine, fichier texte temporaire, copies des versions.
    var photo = Snapshot.Take(options);
    var copies = P("copies hors surveillance");
    var rt = new LiveWatcher(new SnapshotOptions { Roots = { P("svprog") }, Exclusions = options.Exclusions }, photo, copies);
    var ini = P("svprog", "Chat.ini");
    var original = File.ReadAllText(ini);
    void Pause() => Thread.Sleep(300);
    File.WriteAllText(ini, "[Chat]\r\nPoste=2\r\nPatient=12345\r\n"); Pause();
    File.WriteAllText(ini, original); Pause();
    File.WriteAllText(P("svprog", "echange.xml"), "<patient id=\"7\"/>"); Pause();
    File.Delete(P("svprog", "echange.xml")); Pause();
    var seen = rt.Stop();
    if (seen.Count > 0)
    {
        var iniEvents = seen.Where(e => Path.GetFileName(e.Path) == "Chat.ini" && e.Kind == "Modifié").ToList();
        Check(iniEvents.Count == 2, $"Deux versions de Chat.ini gardées (modifiée puis remise), trouvé {iniEvents.Count}");
        Check(iniEvents[0].IniChanges!.Contains("~ [Chat] Poste : 1 → 2") && iniEvents[0].IniChanges!.Contains("+ [Chat] Patient = 12345"),
            "Première écriture comparée à la photo avant");
        Check(iniEvents[1].IniChanges!.Contains("~ [Chat] Poste : 2 → 1") && iniEvents[1].IniChanges!.Contains("- [Chat] Patient (était 12345)"),
            "Retour à l'état d'origine comparé à la version précédente vue");
        var xml = seen.Where(e => Path.GetFileName(e.Path) == "echange.xml").ToList();
        Check(xml.Any(e => e.Text == "<patient id=\"7\"/>" && e.Kind != "Supprimé"), "Contenu du fichier temporaire lu avant sa suppression");
        Check(xml.Any(e => e.Kind == "Supprimé" && e.Text == "<patient id=\"7\"/>" && e.Note!.Contains("dernier contenu")), "Suppression : dernier contenu vu conservé");
        Check(Directory.GetFiles(copies).Length >= 3 && Directory.GetFiles(copies).Any(f => File.ReadAllText(f).Contains("Patient=12345")),
            "Copie gardée de chaque version, y compris celle qui n'est pas restée");
        Check(LiveWatcher.Describe(iniEvents[0]).Contains("Clés modifiées") && LiveWatcher.Describe(iniEvents[0]).Contains("UserCurrent") == false, "Détail d'un événement");
        var after2 = Snapshot.Take(options, photo);
        Check(!SnapshotComparer.Compare(photo, after2).Any(c => Path.GetFileName(c.Path) == "Chat.ini" && c.Kind != ChangeKind.DateSeulement),
            "Avant/après ne voit pas la modification qui n'est pas restée : seul le temps réel la montre");
        var rep = Report.Build(new[] { new ActionResult { Name = "Temps réel", Events = seen } }, withDetails: true);
        Check(rep.Contains("Patient=12345"), "Rapport : contenu vu en temps réel inclus");
    }
    else Console.WriteLine("(surveillance en temps réel non disponible sur ce système : tests temps réel ignorés)");
}
finally
{
    Directory.Delete(root, recursive: true);
}

// 7. Différences texte et décodage.
var diff = TextDiff.Lines("a\nb\nc\nd", "a\nB\nc\nd\ne");
Check(diff.Count(d => d.Op == TextDiff.Op.Removed) == 1 && diff.Count(d => d.Op == TextDiff.Op.Added) == 2, "Diff : une ligne changée, une ajoutée");
var formatted = TextDiff.Format(string.Join("\n", Enumerable.Range(1, 50)), string.Join("\n", Enumerable.Range(1, 50).Select(i => i == 25 ? "X" : i.ToString())));
Check(formatted.Contains("-    25 | 25") && formatted.Contains("+    25 | X") && formatted.Contains("…") && !formatted.Contains("| 10\n"), "Diff formaté avec contexte limité");
Check(Snapshot.Decode(Encoding.Latin1.GetBytes("Opérateur=Médecin")) == "Opérateur=Médecin", "ANSI/Latin-1 décodé");
Check(Snapshot.Decode(Encoding.UTF8.GetBytes("é")) == "é", "UTF-8 décodé");
var filter = new PathFilter(new[] { "*.mdb", @"Photos\*", @"C:\Studiov2000\VNC\*" });
Check(filter.IsExcluded(@"C:\Studiov2000\Fichier\Public.MDB"), "Motif de nom");
if (OperatingSystem.IsWindows()) Check(filter.IsExcluded(@"C:\Studiov2000\Photos\44.000", @"C:\Studiov2000"), "Motif de chemin relatif");
Check(filter.IsExcluded(@"C:\Studiov2000\VNC\tv.exe"), "Motif de chemin complet");
Check(!filter.IsExcluded(@"C:\Studiov2000\STUDIOV.INI", @"C:\Studiov2000"), "Fichier non exclu");

Console.WriteLine($"FileTrace : {checks} vérifications réussies.");
