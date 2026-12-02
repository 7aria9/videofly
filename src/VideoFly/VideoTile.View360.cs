using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LibVLCSharp.Shared;

namespace VideoFly;

/// <summary>
/// Vidéos VR (360° et VR180) : bouton « 360° » à côté de la relecture automatique (clic : activer / désactiver ;
/// clic droit : choisir le format), détection automatique, et choix fait à la main mémorisé pour chaque fichier.
/// <para>
/// Détection, dans l'ordre : choix mémorisé ; métadonnées du fichier (lues par LibVLC ou directement dans le fichier) ;
/// image dont les deux moitiés montrent la même scène (vidéo 3D, une image par œil, même sans métadonnées :
/// fichier recoupé ou réencodé) ; image 2:1 avec « 360 » ou « VR » dans le nom.
/// </para>
/// </summary>
public partial class VideoTile
{
    private bool _is360;
    private VrFormat _vrFormat = VrFormat.Mono360;
    private bool _360Manual;        // choix fait à la main (ou mémorisé) : la détection ne le remet pas en cause
    private bool _formatFromFile;   // métadonnées trouvées : inutile d'analyser l'image
    private int _probeToken;        // ignore le résultat d'une analyse de fichier devenue obsolète
    private int _videoWidth, _videoHeight;
    private SavedTile? _pendingVr;  // session restaurée : vue VR à remettre au premier élément lu

    // Analyse de l'image (vidéo 3D sans métadonnées) : quelques essais pendant les premières secondes.
    private const int FrameChecksPerItem = 15;
    private int _frameChecksLeft;
    private int _frameCheckTick;

    // « 360 », « VR » ou « equirect… » comme mot à part dans le nom du fichier (ex. « plage_360.mp4 », « Concert VR.mkv »).
    private static readonly Regex Name360Hint =
        new(@"(?<![a-z0-9])(360|vr|vr360|360vr|vr180|180vr)(?![a-z0-9])|equirect", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>La vignette affiche la vidéo en vue VR (360° ou 180°).</summary>
    public bool Is360 => _is360 && !_closed;

    /// <summary>Touches du clavier pour regarder autour (vignette active en vue VR). Vrai si la touche a servi.</summary>
    public bool Handle360Key(Key key)
    {
        if (!Is360) return false;
        if (!Video360.HandleKey(key)) return false;
        ShowControls();
        return true;
    }

    // ---------------------------------------------------------------- Détection

    /// <summary>Nouvel élément de la playlist : choix mémorisé pour ce fichier, sinon détection.</summary>
    private void Begin360ForItem(PlaylistItem item)
    {
        int token = ++_probeToken;
        _formatFromFile = false;
        _frameChecksLeft = 0;
        _videoWidth = _videoHeight = 0;

        if (item.IsAudio)
        {
            _pendingVr = null;
            _360Manual = true;
            Set360(false);
            return;
        }
        if (_pendingVr is { Vr: bool savedVr } pending)
        {
            // Session restaurée : même vue que lors de l'enregistrement (format, direction du regard, zoom).
            _pendingVr = null;
            _360Manual = true;
            Set360(savedVr, ParseFormat(pending.VrFormat) ?? VrFormat.Mono360, resetView: true);
            if (savedVr) Video360.RestoreView(pending.VrYaw, pending.VrPitch, pending.VrFov, pending.VrBackOff);
            return;
        }
        if (_settings.Get360Choice(item.Path) is { } remembered)
        {
            _360Manual = true;
            Set360(remembered.Is360, ParseFormat(remembered.Format) ?? VrFormat.Mono360, resetView: true);
            return;
        }

        _360Manual = false;
        _frameChecksLeft = FrameChecksPerItem;
        Set360(false);

        // En parallèle : métadonnées 360° lues directement dans le fichier (LibVLC ne les remonte pas toujours).
        string path = item.Path;
        _ = ProbeFileAsync(token, path);
    }

    private async Task ProbeFileAsync(int token, string path)
    {
        var result = await Task.Run(() => Spherical360Probe.Probe(path));
        if (_closed || token != _probeToken || _360Manual || !result.Is360) return;
        _formatFromFile = true;
        var format = result.Stereo switch
        {
            Stereo360Layout.TopBottom => VrFormat.TopBottom360,
            Stereo360Layout.SideBySide => VrFormat.SideBySide360,
            Stereo360Layout.Mono => VrFormat.Mono360,
            _ => GuessFormatFromShape(_videoWidth, _videoHeight) ?? VrFormat.Mono360,
        };
        Set360(true, format, resetView: !_is360);
    }

    /// <summary>Taille de l'image connue (première image) : métadonnées LibVLC, ou forme de l'image et nom du fichier.</summary>
    private void OnVideoSizeFor360(int width, int height)
    {
        _videoWidth = width;
        _videoHeight = height;
        if (_360Manual || _current == null || _isAudio) return;

        var shape = GuessFormatFromShape(width, height);
        if (HasEquirectangularTrack())
        {
            _formatFromFile = true;
            Set360(true, shape ?? VrFormat.Mono360, resetView: !_is360);
        }
        else if (!_is360 && shape != null && Name360Hint.IsMatch(Path.GetFileNameWithoutExtension(_current.Path)))
        {
            // Nom évocateur : 360° tout de suite ; l'analyse de l'image corrigera en VR180 s'il y a deux images.
            Set360(true, shape.Value, resetView: true);
        }
    }

    private bool HasEquirectangularTrack()
    {
        try
        {
            if (_media == null) return false;
            foreach (var track in _media.Tracks)
            {
                if (track.TrackType == TrackType.Video && track.Data.Video.Projection == VideoProjection.Equirectangular)
                    return true;
            }
        }
        catch (Exception)
        {
            // Informations de pistes indisponibles.
        }
        return false;
    }

    /// <summary>
    /// Format le plus probable d'après la forme de l'image : 2:1 = 360° (ou VR180 3D, que l'analyse de l'image
    /// distingue), carré = 360° 3D haut/bas, 4:1 = 360° 3D côte à côte. Null si la forme ne correspond à aucun format VR.
    /// </summary>
    private static VrFormat? GuessFormatFromShape(int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        double ratio = (double)width / height;
        if (Math.Abs(ratio - 2) < 0.03) return VrFormat.Mono360;
        if (Math.Abs(ratio - 1) < 0.05) return VrFormat.TopBottom360;
        if (Math.Abs(ratio - 4) < 0.15) return VrFormat.SideBySide360;
        return null;
    }

    /// <summary>
    /// Appelé par la minuterie de la vignette (4 fois par seconde) : une fois par seconde, tant que ce n'est pas
    /// tranché, on regarde si l'image contient deux fois la même scène (une image par œil).
    /// </summary>
    private void Check360Frame()
    {
        if (_frameChecksLeft <= 0 || _360Manual || _formatFromFile || _current == null || _isAudio) return;
        if (++_frameCheckTick % 4 != 0) return;
        if (_renderer.FramesDisplayed == 0 || VideoImage.Source is not WriteableBitmap bitmap) return;

        double ratio = bitmap.PixelHeight > 0 ? (double)bitmap.PixelWidth / bitmap.PixelHeight : 0;
        bool twoByOne = Math.Abs(ratio - 2) < 0.03;
        bool square = Math.Abs(ratio - 1) < 0.05;
        if (!twoByOne && !square)
        {
            _frameChecksLeft = 0; // pas une forme de vidéo VR 3D
            return;
        }

        _frameChecksLeft--;
        switch (StereoFrameAnalyzer.Analyze(bitmap, sideBySide: twoByOne))
        {
            case StereoFrameAnalyzer.Verdict.Stereo:
                _frameChecksLeft = 0;
                // 2:1 avec deux images côte à côte : VR180 3D. Carré avec deux images l'une sur l'autre : 360° 3D.
                Set360(true, twoByOne ? VrFormat.SideBySide180 : VrFormat.TopBottom360, resetView: !_is360);
                break;
            case StereoFrameAnalyzer.Verdict.NotStereo:
                _frameChecksLeft = 0;
                break;
            // Image trop uniforme (écran noir, titre…) : on réessaiera à la prochaine seconde.
        }
    }

    // ---------------------------------------------------------------- Bouton et menu

    private void View360Button_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null || _isAudio) return;
        ChooseManually(!_is360, _vrFormat);
    }

    private void ChooseManually(bool enable, VrFormat format)
    {
        if (_current == null || _isAudio) return;
        _360Manual = true;
        _frameChecksLeft = 0;
        _settings.Set360Choice(_current.Path, enable, enable ? format.ToString() : null);
        Set360(enable, format, resetView: true);
    }

    /// <summary>Clic droit sur le bouton : choix du format, ou retour à la détection automatique.</summary>
    private void View360Button_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (View360Button.ContextMenu is not { } menu || _current == null || _isAudio)
        {
            e.Handled = true; // pas de menu sans vidéo
            return;
        }
        menu.Items.Clear();
        void Add(string header, bool isChecked, Action action)
        {
            var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = isChecked };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        Add("Vue normale", !_is360, () => ChooseManually(false, _vrFormat));
        menu.Items.Add(new Separator());
        foreach (var (format, label) in FormatLabels)
            Add(label, _is360 && _vrFormat == format, () => ChooseManually(true, format));
        menu.Items.Add(new Separator());
        Add("Détection automatique", !_360Manual, ResetToAutomatic);
    }

    private static readonly (VrFormat Format, string Label)[] FormatLabels =
    {
        (VrFormat.Mono360, "360°"),
        (VrFormat.TopBottom360, "360° 3D (haut / bas)"),
        (VrFormat.SideBySide360, "360° 3D (côte à côte)"),
        (VrFormat.SideBySide180, "180° 3D (côte à côte, VR180)"),
        (VrFormat.Mono180, "180°"),
    };

    /// <summary>Oublie le choix fait à la main pour ce fichier et relance la détection.</summary>
    private void ResetToAutomatic()
    {
        if (_current == null) return;
        _settings.Forget360Choice(_current.Path);
        int width = _videoWidth, height = _videoHeight;
        Begin360ForItem(_current);
        if (width > 0 && height > 0) OnVideoSizeFor360(width, height);
    }

    private static VrFormat? ParseFormat(string? text) =>
        Enum.TryParse(text, out VrFormat format) ? format : null;

    // ---------------------------------------------------------------- Affichage

    private void Set360(bool enable, bool resetView = false) => Set360(enable, _vrFormat, resetView);

    private void Set360(bool enable, VrFormat format, bool resetView)
    {
        _vrFormat = format;
        Video360.Format = format;
        if (enable && resetView) Video360.ResetView();
        _is360 = enable;
        UpdateVideoSurface();
    }

    /// <summary>Affichage normal (image à plat) ou VR (sphère), et état du bouton « 360° ».</summary>
    private void UpdateVideoSurface()
    {
        bool video = _current != null && !_isAudio;
        VideoImage.Visibility = video && !_is360 ? Visibility.Visible : Visibility.Collapsed;
        Video360.Visibility = video && _is360 ? Visibility.Visible : Visibility.Collapsed;

        View360Button.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
        View360Button.Content = _is360 && _vrFormat is VrFormat.SideBySide180 or VrFormat.Mono180 ? "180°" : "360°";
        View360Button.Foreground = (Brush)FindResource(_is360 ? "AccentBrush" : "FaintTextBrush");
        string label = FormatLabels.First(f => f.Format == _vrFormat).Label;
        View360Button.ToolTip = _is360
            ? $"Vue VR : {label} (cliquer-glisser pour regarder autour, molette pour zoomer, Ctrl + molette pour le volume).\nClic droit : changer de format."
            : "Vue VR : désactivée (cliquer pour forcer la vue 360°).\nClic droit : choisir le format (360°, 180°, 3D…).";
    }
}

/// <summary>
/// Reconnaît une vidéo 3D (une image par œil) sans métadonnées : les deux moitiés de l'image montrent la même scène,
/// à un léger décalage près. On compare une grille de petites zones des deux moitiés, en retirant la moyenne de chaque
/// ligne (le ciel clair en haut et le sol sombre en bas se ressemblent dans n'importe quelle vidéo 360°).
/// </summary>
internal static class StereoFrameAnalyzer
{
    public enum Verdict { Unknown, Stereo, NotStereo }

    private const int Rows = 24;
    private const int Columns = 48;

    public static Verdict Analyze(WriteableBitmap bitmap, bool sideBySide)
    {
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
        if (width < 2 * Columns || height < 2 * Rows) return Verdict.Unknown;

        // Moitié comparée : gauche / droite, ou haut / bas.
        int halfW = sideBySide ? width / 2 : width;
        int halfH = sideBySide ? height : height / 2;
        int window = Math.Max(1, halfW / Columns / 2); // petite moyenne horizontale : tolère le décalage entre les yeux
        int stride = width * 4;
        var line = new byte[stride];
        var lineB = sideBySide ? line : new byte[stride];

        var a = new double[Rows * Columns];
        var b = new double[Rows * Columns];
        try
        {
            for (int r = 0; r < Rows; r++)
            {
                int y = (int)((r + 0.5) * halfH / Rows);
                bitmap.CopyPixels(new Int32Rect(0, y, width, 1), line, stride, 0);
                if (!sideBySide) bitmap.CopyPixels(new Int32Rect(0, y + halfH, width, 1), lineB, stride, 0);

                double meanA = 0, meanB = 0;
                for (int c = 0; c < Columns; c++)
                {
                    int x = Math.Max(0, (int)((c + 0.5) * halfW / Columns) - window / 2);
                    a[r * Columns + c] = Luminance(line, x, window);
                    b[r * Columns + c] = Luminance(lineB, x + (sideBySide ? halfW : 0), window);
                    meanA += a[r * Columns + c];
                    meanB += b[r * Columns + c];
                }
                meanA /= Columns;
                meanB /= Columns;
                for (int c = 0; c < Columns; c++)
                {
                    a[r * Columns + c] -= meanA;
                    b[r * Columns + c] -= meanB;
                }
            }
        }
        catch (Exception)
        {
            return Verdict.Unknown; // image en cours de changement de taille
        }

        double varA = 0, varB = 0, cov = 0;
        for (int i = 0; i < a.Length; i++)
        {
            varA += a[i] * a[i];
            varB += b[i] * b[i];
            cov += a[i] * b[i];
        }
        int n = a.Length;
        double stdA = Math.Sqrt(varA / n), stdB = Math.Sqrt(varB / n);
        if (stdA < 6 || stdB < 6) return Verdict.Unknown; // image presque uniforme : rien à comparer
        double correlation = cov / Math.Sqrt(varA * varB);
        if (correlation >= 0.8) return Verdict.Stereo;
        if (correlation < 0.4) return Verdict.NotStereo;
        return Verdict.Unknown;
    }

    /// <summary>Luminance moyenne de <paramref name="count"/> pixels BGRA à partir de <paramref name="x"/>.</summary>
    private static double Luminance(byte[] line, int x, int count)
    {
        double sum = 0;
        int end = Math.Min(line.Length / 4, x + count);
        int used = 0;
        for (int i = x; i < end; i++, used++)
        {
            int o = i * 4;
            sum += 0.114 * line[o] + 0.587 * line[o + 1] + 0.299 * line[o + 2];
        }
        return used > 0 ? sum / used : 0;
    }
}
