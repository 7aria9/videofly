using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace VideoFly;

/// <summary>
/// Marqueurs sur la barre de progression (deux au plus) : clic droit pour poser le premier puis le second
/// (remis dans l'ordre si le second est avant le premier) ; clic droit sur un marqueur pour l'enlever ;
/// clic droit ailleurs quand les deux sont posés : on recommence avec un nouveau premier marqueur.
/// Avec deux marqueurs et la relecture automatique activée, la lecture boucle entre eux.
/// Les marqueurs appartiennent à l'élément en cours de la playlist et sont enregistrés dans la session.
/// </summary>
public partial class VideoTile
{
    private long _markerA = -1, _markerB = -1; // en ms ; -1 = pas de marqueur
    private string? _markersPath;              // fichier auquel les marqueurs appartiennent
    private SavedTile? _pendingMarkers;        // session restaurée : marqueurs à remettre au premier élément lu
    private readonly DispatcherTimer _loopTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };

    private const double MarkerHitTolerance = 6; // pixels : clic droit sur un marqueur pour l'enlever
    private const long MinLoopMs = 200;           // boucle d'au moins 0,2 s

    private bool IsMarkersOfCurrent =>
        _current != null && string.Equals(_markersPath, _current.Path, StringComparison.OrdinalIgnoreCase);

    private bool HasLoop => _markerA >= 0 && _markerB > _markerA;

    private void InitMarkers()
    {
        SeekSlider.AddHandler(PreviewMouseRightButtonUpEvent, new MouseButtonEventHandler(SeekSlider_RightClick), true);
        SeekSlider.SizeChanged += (_, _) => UpdateMarkerLayer();
        _loopTimer.Tick += (_, _) => CheckLoop();
    }

    /// <summary>Nouvel élément : les marqueurs restent s'il s'agit du même fichier (relecture), sinon ils disparaissent.</summary>
    private void BeginMarkersForItem(PlaylistItem item)
    {
        if (_pendingMarkers is { } saved)
        {
            _pendingMarkers = null;
            _markersPath = item.Path;
            _markerA = saved.MarkerAMs ?? -1;
            _markerB = saved.MarkerBMs ?? -1;
            NormalizeMarkers();
        }
        else if (!string.Equals(_markersPath, item.Path, StringComparison.OrdinalIgnoreCase))
        {
            _markerA = _markerB = -1;
            _markersPath = item.Path;
        }
        OnMarkersChanged();
    }

    private void SeekSlider_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        long length = _player.Length;
        if (_closed || _current == null || length <= 0) return;
        if (TrackValueFromPoint(e) is not double value) return;
        long ms = (long)(value / SeekSlider.Maximum * length);
        double x = MarkerX(ms, length);

        // Clic droit sur un marqueur : on l'enlève.
        if (_markerB >= 0 && Math.Abs(MarkerX(_markerB, length) - x) <= MarkerHitTolerance) _markerB = -1;
        else if (_markerA >= 0 && Math.Abs(MarkerX(_markerA, length) - x) <= MarkerHitTolerance) _markerA = -1;
        else if (_markerA < 0) _markerA = ms;
        else if (_markerB < 0) _markerB = ms;
        else
        {
            // Deux marqueurs déjà posés : on recommence avec celui-ci comme premier.
            _markerA = ms;
            _markerB = -1;
        }

        _markersPath = _current.Path;
        NormalizeMarkers();
        OnMarkersChanged();
    }

    /// <summary>Le premier marqueur reste celui de gauche ; un marqueur seul est toujours le premier.</summary>
    private void NormalizeMarkers()
    {
        if (_markerA < 0 && _markerB >= 0) (_markerA, _markerB) = (_markerB, -1);
        if (_markerA >= 0 && _markerB >= 0)
        {
            if (_markerB < _markerA) (_markerA, _markerB) = (_markerB, _markerA); // second avant le premier : on inverse
            if (_markerB - _markerA < MinLoopMs) _markerB = -1; // deux clics au même endroit : un seul marqueur
        }
    }

    private void OnMarkersChanged()
    {
        UpdateMarkerLayer();
        UpdateLoopTimer();
    }

    private void UpdateLoopTimer()
    {
        bool active = HasLoop && _repeat && !_closed;
        if (active && !_loopTimer.IsEnabled) _loopTimer.Start();
        else if (!active && _loopTimer.IsEnabled) _loopTimer.Stop();
    }

    /// <summary>Arrivé au second marqueur : retour au premier.</summary>
    private void CheckLoop()
    {
        if (_closed || !HasLoop || !_repeat || _isSeeking || !_player.IsPlaying) return;
        if (_trickMode == TrickMode.Rewind) return; // le retour rapide recule de lui-même
        if (_player.Time >= _markerB)
        {
            _player.Time = _markerA;
            if (_trickMode == TrickMode.Forward) ResetSpeed();
        }
    }

    /// <summary>Fin du fichier atteinte (second marqueur tout au bout) : on repart du premier marqueur.</summary>
    private bool TryLoopAtEnd()
    {
        if (!HasLoop || !_repeat || _current == null) return false;
        PlayItem(_current, _markerA);
        return true;
    }

    // ---------------------------------------------------------------- Affichage

    private double TrackOffset(out double usableWidth)
    {
        double thumb = 0, width = SeekSlider.ActualWidth;
        if (SeekSlider.Template?.FindName("PART_Track", SeekSlider) is Track track && track.ActualWidth > 0)
        {
            width = track.ActualWidth;
            thumb = track.Thumb?.ActualWidth ?? 0;
        }
        usableWidth = Math.Max(0, width - thumb);
        return thumb / 2;
    }

    private double MarkerX(long ms, long length)
    {
        double offset = TrackOffset(out double usable);
        return offset + Math.Clamp((double)ms / length, 0, 1) * usable;
    }

    private double? TrackValueFromPoint(MouseEventArgs e)
    {
        double max = SeekSlider.Maximum;
        double offset = TrackOffset(out double usable);
        if (usable <= 0) return null;
        double value = (e.GetPosition(SeekSlider).X - offset) / usable * max;
        return double.IsNaN(value) ? null : Math.Clamp(value, 0, max);
    }

    private long _markerLayerLength;

    /// <summary>Dessine les marqueurs (et la zone de boucle) au-dessus de la barre de progression.</summary>
    private void UpdateMarkerLayer()
    {
        MarkerLayer.Children.Clear();
        long length = _player.Length;
        _markerLayerLength = length;
        if (length <= 0 || _markerA < 0) return;

        var accent = (Brush)FindResource("AccentBrush");
        double height = SeekSlider.ActualHeight;
        if (HasLoop)
        {
            double xa = MarkerX(_markerA, length), xb = MarkerX(_markerB, length);
            var band = new Rectangle { Width = Math.Max(1, xb - xa), Height = 7, Fill = accent, Opacity = 0.35, RadiusX = 2, RadiusY = 2 };
            Canvas.SetLeft(band, xa);
            Canvas.SetTop(band, (height - 7) / 2);
            MarkerLayer.Children.Add(band);
        }
        AddMarker(_markerA, "A");
        if (_markerB >= 0) AddMarker(_markerB, "B");

        void AddMarker(long ms, string label)
        {
            double x = MarkerX(ms, length);
            var bar = new Rectangle { Width = 3, Height = height + 4, Fill = Brushes.White, RadiusX = 1, RadiusY = 1 };
            Canvas.SetLeft(bar, x - 1.5);
            Canvas.SetTop(bar, -2);
            MarkerLayer.Children.Add(bar);
            var text = new TextBlock { Text = label, FontSize = 9, FontWeight = FontWeights.Bold, Foreground = accent };
            Canvas.SetLeft(text, x - 3);
            Canvas.SetTop(text, -13);
            MarkerLayer.Children.Add(text);
        }
    }

    /// <summary>La durée n'est connue qu'après l'ouverture : on redessine les marqueurs à ce moment-là.</summary>
    private void RefreshMarkersIfLengthChanged()
    {
        if (_markerA >= 0 && _player.Length != _markerLayerLength) UpdateMarkerLayer();
    }
}
