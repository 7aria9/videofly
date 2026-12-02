using System.IO;
using System.Text.Json;

namespace VideoFly;

/// <summary>Réglages de l'application, enregistrés dans %AppData%\VideoFly\settings.json.</summary>
public sealed class AppSettings
{
    /// <summary>Adapter la vignette à la taille de la vidéo à l'ouverture d'un fichier.</summary>
    public bool AutoResizeWindowToVideo { get; set; } = true;

    /// <summary>Organisation automatique des vignettes : réappliquée à chaque ouverture, fermeture ou redimensionnement.</summary>
    public bool AutoLayout { get; set; }

    /// <summary>Disposition choisie (voir <see cref="TileLayouts"/>).</summary>
    public string? LayoutId { get; set; }

    /// <summary>Volume des nouvelles vignettes (0 à 250 ; au-delà de 100 le son est amplifié), mémorisé d'une session à l'autre.</summary>
    public int Volume { get; set; } = 80;

    /// <summary>Que faire des vidéos ouvertes quand on ferme VideoFly.</summary>
    public SessionCloseMode OnClose { get; set; } = SessionCloseMode.Ask;

    /// <summary>Vidéos ouvertes à la dernière fermeture (si l'utilisateur a choisi de les garder).</summary>
    public List<SavedTile>? Session { get; set; }

    /// <summary>Taille de la zone des vignettes quand <see cref="Session"/> a été enregistrée (pour remettre à l'échelle).</summary>
    public double SessionDesktopWidth { get; set; }
    public double SessionDesktopHeight { get; set; }

    /// <summary>Place et taille de la fenêtre principale à la dernière fermeture.</summary>
    public WindowPlacement? Window { get; set; }

    /// <summary>Historique des vidéos ouvertes, la plus récente en premier.</summary>
    public List<HistoryEntry> History { get; set; } = new();

    public const int MaxHistory = 20;

    /// <summary>Place la vidéo en tête de l'historique (sans perdre sa dernière position).</summary>
    public HistoryEntry AddToHistory(string path)
    {
        var entry = FindInHistory(path) ?? new HistoryEntry { Path = path };
        History.Remove(entry);
        entry.LastOpened = DateTime.Now;
        History.Insert(0, entry);
        if (History.Count > MaxHistory) History.RemoveRange(MaxHistory, History.Count - MaxHistory);
        return entry;
    }

    public HistoryEntry? FindInHistory(string path) =>
        History.FirstOrDefault(h => string.Equals(h.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Choix faits à la main pour l'affichage 360° (prioritaires sur la détection automatique),
    /// le plus récent en premier. Les plus anciens sont oubliés au-delà de <see cref="Max360Choices"/>.
    /// </summary>
    public List<View360Choice> View360Choices { get; set; } = new();

    public const int Max360Choices = 200;

    public View360Choice? Get360Choice(string path) =>
        View360Choices.FirstOrDefault(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase));

    public void Forget360Choice(string path) =>
        View360Choices.RemoveAll(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase));

    public void Set360Choice(string path, bool is360, string? format)
    {
        if (string.IsNullOrEmpty(path)) return;
        Forget360Choice(path);
        View360Choices.Insert(0, new View360Choice { Path = path, Is360 = is360, Format = format });
        if (View360Choices.Count > Max360Choices)
            View360Choices.RemoveRange(Max360Choices, View360Choices.Count - Max360Choices);
    }

    /// <summary>Mémorise où on s'est arrêté dans la vidéo.</summary>
    public void UpdatePosition(string path, long positionMs, long lengthMs)
    {
        var entry = FindInHistory(path);
        if (entry == null) return;
        entry.PositionMs = positionMs;
        if (lengthMs > 0) entry.LengthMs = lengthMs;
    }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VideoFly", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            // Fichier illisible : on repart des valeurs par défaut.
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Pas bloquant si l'enregistrement échoue.
        }
    }
}

/// <summary>Une vidéo de l'historique.</summary>
public sealed class HistoryEntry
{
    public string Path { get; set; } = "";
    public DateTime LastOpened { get; set; }

    /// <summary>Dernière position de lecture (0 si la vidéo a été vue jusqu'au bout).</summary>
    public long PositionMs { get; set; }

    public long LengthMs { get; set; }

    /// <summary>Position où reprendre, ou 0 si ça ne vaut pas la peine (tout début ou toute fin).</summary>
    public long ResumePositionMs =>
        PositionMs > 5000 && (LengthMs <= 0 || PositionMs < LengthMs - 10000) ? PositionMs : 0;
}

/// <summary>À la fermeture : garder les vidéos ouvertes pour le prochain lancement ?</summary>
public enum SessionCloseMode
{
    Ask,
    AlwaysKeep,
    NeverKeep,
}

/// <summary>Une vignette mémorisée à la fermeture : contenu, place dans la fenêtre et moment de lecture.</summary>
public sealed class SavedTile
{
    public List<string> Items { get; set; } = new();
    public int CurrentIndex { get; set; }
    public long PositionMs { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
    public int Volume { get; set; } = 80;
    public bool Muted { get; set; }
    public bool Repeat { get; set; } = true;

    /// <summary>
    /// Vue VR de l'élément en cours : vrai = 360° / 180°, faux = vue normale, absent (anciennes sessions) = détection.
    /// </summary>
    public bool? Vr { get; set; }

    /// <summary>Format VR (nom d'une valeur de <see cref="VideoFly.VrFormat"/>).</summary>
    public string? VrFormat { get; set; }

    /// <summary>Direction du regard et zoom en vue VR (degrés ; recul en rayons de sphère).</summary>
    public double VrYaw { get; set; }
    public double VrPitch { get; set; }
    public double VrFov { get; set; }
    public double VrBackOff { get; set; }

    /// <summary>Marqueurs de l'élément en cours sur la barre de progression (ms) ; avec les deux, boucle entre eux.</summary>
    public long? MarkerAMs { get; set; }
    public long? MarkerBMs { get; set; }
}

/// <summary>Affichage 360° choisi à la main pour un fichier.</summary>
public sealed class View360Choice
{
    public string Path { get; set; } = "";
    public bool Is360 { get; set; }

    /// <summary>Format VR choisi (nom d'une valeur de <see cref="VrFormat"/>) ; absent : 360° simple.</summary>
    public string? Format { get; set; }
}

/// <summary>Place de la fenêtre principale (taille « normale » même si elle était agrandie).</summary>
public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
}
