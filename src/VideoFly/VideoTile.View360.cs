using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using LibVLCSharp.Shared;

namespace VideoFly;

/// <summary>
/// Vidéos 360° (équirectangulaires) : bouton « 360° » à côté de la relecture automatique,
/// détection automatique à l'ouverture, et choix fait à la main mémorisé pour chaque fichier.
/// </summary>
public partial class VideoTile
{
    private bool _is360;
    private bool _360Decided;  // choix mémorisé ou détection déjà faite pour l'élément en cours
    private bool _360Manual;   // choix fait à la main (bouton) : la détection ne le remet pas en cause
    private Stereo360Layout? _probedStereo; // disposition stéréo lue dans le fichier
    private int _probeToken;   // ignore le résultat d'une analyse de fichier devenue obsolète

    // « 360 », « VR » ou « equirect… » comme mot à part dans le nom du fichier (ex. « plage_360.mp4 », « Concert VR.mkv »).
    private static readonly Regex Name360Hint =
        new(@"(?<![a-z0-9])(360|vr|vr360|360vr)(?![a-z0-9])|equirect", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>La vignette affiche la vidéo en 360°.</summary>
    public bool Is360 => _is360 && !_closed;

    /// <summary>Touches du clavier pour regarder autour (vignette active en 360°). Vrai si la touche a servi.</summary>
    public bool Handle360Key(Key key)
    {
        if (!Is360) return false;
        if (!Video360.HandleKey(key)) return false;
        ShowControls();
        return true;
    }

    /// <summary>Nouvel élément de la playlist : choix mémorisé pour ce fichier, sinon détection à la première image.</summary>
    private void Begin360ForItem(PlaylistItem item)
    {
        int token = ++_probeToken;
        _probedStereo = null;
        if (item.IsAudio)
        {
            _360Decided = _360Manual = true;
            Set360(false);
            return;
        }
        if (_settings.Get360Choice(item.Path) is bool remembered)
        {
            _360Decided = _360Manual = true;
            Set360(remembered, resetView: true);
        }
        else
        {
            _360Decided = _360Manual = false;
            Set360(false);
        }

        // En parallèle : métadonnées 360° lues directement dans le fichier (LibVLC ne les remonte pas toujours),
        // et disposition stéréo éventuelle.
        string path = item.Path;
        Task.Run(() => Spherical360Probe.Probe(path)).ContinueWith(t =>
        {
            if (t.IsFaulted) return;
            OnUi(() => OnFileProbed(token, t.Result));
        }, TaskScheduler.Default);
    }

    private void OnFileProbed(int token, Spherical360Probe.Result result)
    {
        if (token != _probeToken || _current == null || _isAudio) return;
        _probedStereo = result.Stereo;
        if (_probedStereo is { } stereo) Video360.StereoLayout = stereo;
        if (result.Is360 && !_360Manual && !_is360)
        {
            _360Decided = true;
            Set360(true, resetView: true);
        }
    }

    /// <summary>Taille de l'image connue (première image) : on regarde si c'est une vidéo 360°.</summary>
    private void OnVideoSizeFor360(int width, int height)
    {
        Video360.StereoLayout = _probedStereo ?? GuessStereoLayout(width, height);
        if (_360Decided || _current == null || _isAudio) return;
        _360Decided = true;
        if (Detect360(_current.Path, width, height)) Set360(true, resetView: true);
    }

    /// <summary>
    /// Métadonnées de projection (YouTube, caméras 360° : Insta360, GoPro Max, Ricoh Theta…) ;
    /// à défaut, forme de l'image (2:1, ou une image par œil) et nom de fichier évocateur.
    /// </summary>
    private bool Detect360(string path, int width, int height)
    {
        try
        {
            if (_media != null)
            {
                foreach (var track in _media.Tracks)
                {
                    if (track.TrackType == TrackType.Video && track.Data.Video.Projection == VideoProjection.Equirectangular)
                        return true;
                }
            }
        }
        catch (Exception)
        {
            // Informations de pistes indisponibles : on se rabat sur le format et le nom.
        }

        // Image 2:1 (mono) ou deux images, une par œil (carrée ou 4:1).
        bool shapeFits = height > 0 && (Math.Abs((double)width / height - 2) < 0.03
                                        || GuessStereoLayout(width, height) != Stereo360Layout.Mono);
        return shapeFits && Name360Hint.IsMatch(Path.GetFileNameWithoutExtension(path));
    }

    /// <summary>
    /// Une image 360° fait toujours 2:1 : une vidéo carrée contient donc deux images l'une sur l'autre (une par œil),
    /// une vidéo 4:1 deux images côte à côte. On affiche alors seulement celle de l'œil gauche.
    /// </summary>
    private static Stereo360Layout GuessStereoLayout(int width, int height)
    {
        if (width <= 0 || height <= 0) return Stereo360Layout.Mono;
        double ratio = (double)width / height;
        if (Math.Abs(ratio - 1) < 0.05) return Stereo360Layout.TopBottom;
        if (Math.Abs(ratio - 4) < 0.15) return Stereo360Layout.SideBySide;
        return Stereo360Layout.Mono;
    }

    private void View360Button_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null || _isAudio) return;
        bool enable = !_is360;
        _360Decided = _360Manual = true;
        _settings.Set360Choice(_current.Path, enable);
        Set360(enable, resetView: true);
    }

    private void Set360(bool enable, bool resetView = false)
    {
        if (enable && resetView && !_is360) Video360.ResetView();
        _is360 = enable;
        UpdateVideoSurface();
    }

    /// <summary>Affichage normal (image à plat) ou 360° (sphère), et état du bouton « 360° ».</summary>
    private void UpdateVideoSurface()
    {
        bool video = _current != null && !_isAudio;
        VideoImage.Visibility = video && !_is360 ? Visibility.Visible : Visibility.Collapsed;
        Video360.Visibility = video && _is360 ? Visibility.Visible : Visibility.Collapsed;

        View360Button.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
        View360Button.Foreground = (Brush)FindResource(_is360 ? "AccentBrush" : "FaintTextBrush");
        View360Button.ToolTip = _is360
            ? "Vue 360° : activée (cliquer-glisser pour regarder autour, Ctrl + molette pour zoomer)"
            : "Vue 360° : désactivée (cliquer pour forcer la vue 360°)";
    }
}
