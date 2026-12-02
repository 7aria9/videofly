using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace VideoFly;

/// <summary>Disposition des images d'une vidéo 360° : une seule (mono) ou une par œil.</summary>
public enum Stereo360Layout { Mono, TopBottom, SideBySide }

/// <summary>
/// Affichage d'une vidéo 360° (projection équirectangulaire) : l'image est plaquée à l'intérieur d'une sphère
/// et la caméra, placée au centre, regarde dans la direction choisie.
/// <list type="bullet">
/// <item>souris : cliquer-glisser pour regarder autour ; Ctrl + molette pour zoomer ;</item>
/// <item>tactile : glisser avec un doigt, pincer pour zoomer ;</item>
/// <item>clavier (via <see cref="HandleKey"/>) : flèches pour tourner, + / − pour zoomer, 0 pour revenir de face.</item>
/// </list>
/// Le rendu 3D est fait par WPF (carte graphique) ; l'image source est le même bitmap que l'affichage normal.
/// </summary>
public sealed class Video360View : Viewport3D
{
    public const double DefaultFov = 90;
    private const double MinFov = 30;
    private const double MaxFov = 120;
    private const double MaxPitch = 89;
    private const double SphereRadius = 10;
    private const int LongitudeSegments = 96;
    private const int LatitudeSegments = 48;

    private static readonly MeshGeometry3D SphereMesh = CreateInnerSphere();

    private readonly PerspectiveCamera _camera;
    private readonly ImageBrush _brush;
    private double _yaw, _pitch, _fov = DefaultFov;

    // Cliquer-glisser
    private bool _dragging;
    private Point _dragStart;
    private double _dragStartYaw, _dragStartPitch;

    public Video360View()
    {
        ClipToBounds = true;
        IsManipulationEnabled = true; // tactile : glisser et pincer

        _camera = new PerspectiveCamera
        {
            Position = new Point3D(0, 0, 0),
            UpDirection = new Vector3D(0, 1, 0),
            NearPlaneDistance = 0.01,
            FarPlaneDistance = SphereRadius * 4,
        };
        Camera = _camera;

        _brush = new ImageBrush { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(_brush, BitmapScalingMode.Linear);
        var material = new DiffuseMaterial(_brush);

        // On voit la sphère de l'intérieur : la même matière des deux côtés évite de se soucier du sens des triangles.
        // Lumière ambiante blanche : l'image garde exactement ses couleurs.
        var group = new Model3DGroup();
        group.Children.Add(new AmbientLight(Colors.White));
        group.Children.Add(new GeometryModel3D(SphereMesh, material) { BackMaterial = material });
        Children.Add(new ModelVisual3D { Content = group });

        UpdateCamera();
    }

    /// <summary>Image équirectangulaire (le bitmap mis à jour par le lecteur).</summary>
    public ImageSource? Source
    {
        get => _brush.ImageSource;
        set => _brush.ImageSource = value;
    }

    /// <summary>
    /// Vidéo stéréoscopique (une image par œil) : on n'affiche que celle de l'œil gauche.
    /// <see cref="Stereo360Layout.TopBottom"/> : œil gauche en haut ; <see cref="Stereo360Layout.SideBySide"/> : à gauche.
    /// </summary>
    public Stereo360Layout StereoLayout
    {
        get => _stereo;
        set
        {
            _stereo = value;
            _brush.Viewbox = value switch
            {
                Stereo360Layout.TopBottom => new Rect(0, 0, 1, 0.5),
                Stereo360Layout.SideBySide => new Rect(0, 0, 0.5, 1),
                _ => new Rect(0, 0, 1, 1),
            };
        }
    }

    private Stereo360Layout _stereo;

    /// <summary>Direction horizontale du regard, en degrés (0 = centre de l'image, positif vers la droite).</summary>
    public double Yaw => _yaw;

    /// <summary>Direction verticale du regard, en degrés (positif vers le haut).</summary>
    public double Pitch => _pitch;

    /// <summary>Champ de vision horizontal, en degrés.</summary>
    public double FieldOfView => _fov;

    public void SetView(double yaw, double pitch, double fov)
    {
        _yaw = NormalizeYaw(yaw);
        _pitch = Math.Clamp(pitch, -MaxPitch, MaxPitch);
        _fov = Math.Clamp(fov, MinFov, MaxFov);
        UpdateCamera();
    }

    /// <summary>Regard de face, zoom par défaut.</summary>
    public void ResetView() => SetView(0, 0, DefaultFov);

    private void Rotate(double deltaYaw, double deltaPitch) => SetView(_yaw + deltaYaw, _pitch + deltaPitch, _fov);

    private void Zoom(double factor) => SetView(_yaw, _pitch, _fov * factor);

    private static double NormalizeYaw(double yaw)
    {
        yaw %= 360;
        if (yaw > 180) yaw -= 360;
        if (yaw <= -180) yaw += 360;
        return yaw;
    }

    private void UpdateCamera()
    {
        double yaw = _yaw * Math.PI / 180, pitch = _pitch * Math.PI / 180;
        _camera.LookDirection = new Vector3D(
            Math.Sin(yaw) * Math.Cos(pitch),
            Math.Sin(pitch),
            -Math.Cos(yaw) * Math.Cos(pitch));
        _camera.FieldOfView = _fov;
    }

    /// <summary>Degrés de rotation pour un déplacement d'un pixel (l'image suit le pointeur).</summary>
    private double DegreesPerPixel => ActualWidth > 0 ? _fov / ActualWidth : 0.2;

    // ---------------------------------------------------------------- Souris

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount > 1) return; // double-clic : plein écran (géré par la vignette)
        _dragging = true;
        _dragStart = e.GetPosition(this);
        _dragStartYaw = _yaw;
        _dragStartPitch = _pitch;
        CaptureMouse();
        Cursor = Cursors.SizeAll;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndDrag(); return; }
        var delta = e.GetPosition(this) - _dragStart;
        double k = DegreesPerPixel;
        // On « attrape » l'image : glisser vers la droite fait tourner le regard vers la gauche.
        SetView(_dragStartYaw - delta.X * k, _dragStartPitch + delta.Y * k, _fov);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        EndDrag();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragging = false;
        ClearValue(CursorProperty);
    }

    private void EndDrag()
    {
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        // Pas de curseur permanent : la vignette doit pouvoir le masquer pendant la lecture.
        ClearValue(CursorProperty);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        // Ctrl + molette : zoom. La molette seule reste le réglage du volume de la vignette.
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        Zoom(e.Delta > 0 ? 1 / 1.1 : 1.1);
        e.Handled = true;
    }

    // ---------------------------------------------------------------- Tactile

    protected override void OnManipulationStarting(ManipulationStartingEventArgs e)
    {
        base.OnManipulationStarting(e);
        e.ManipulationContainer = this;
        e.Mode = ManipulationModes.Translate | ManipulationModes.Scale;
        e.Handled = true;
    }

    protected override void OnManipulationDelta(ManipulationDeltaEventArgs e)
    {
        base.OnManipulationDelta(e);
        double k = DegreesPerPixel;
        var d = e.DeltaManipulation;
        double scale = (d.Scale.X + d.Scale.Y) / 2;
        double fov = scale > 0.01 ? _fov / scale : _fov; // écarter les doigts = zoomer
        SetView(_yaw - d.Translation.X * k, _pitch + d.Translation.Y * k, fov);
        e.Handled = true;
    }

    protected override void OnManipulationInertiaStarting(ManipulationInertiaStartingEventArgs e)
    {
        base.OnManipulationInertiaStarting(e);
        e.TranslationBehavior.DesiredDeceleration = 0.004; // le regard glisse un peu après un mouvement rapide
        e.ExpansionBehavior.DesiredDeceleration = 0.002;
        e.Handled = true;
    }

    // ---------------------------------------------------------------- Clavier

    /// <summary>Flèches : tourner ; + / − : zoomer ; 0 ou Origine : revenir de face. Vrai si la touche a servi.</summary>
    public bool HandleKey(Key key)
    {
        const double step = 10;
        switch (key)
        {
            case Key.Left: Rotate(-step, 0); return true;
            case Key.Right: Rotate(step, 0); return true;
            case Key.Up: Rotate(0, step); return true;
            case Key.Down: Rotate(0, -step); return true;
            case Key.Add or Key.OemPlus: Zoom(1 / 1.15); return true;
            case Key.Subtract or Key.OemMinus: Zoom(1.15); return true;
            case Key.D0 or Key.NumPad0 or Key.Home: ResetView(); return true;
            default: return false;
        }
    }

    // ---------------------------------------------------------------- Sphère

    /// <summary>
    /// Sphère texturée en équirectangulaire : u = 0..1 de −180° à +180° de longitude (0,5 = devant, axe −Z),
    /// v = 0..1 du pôle nord au pôle sud. La colonne de la couture est dédoublée pour que la texture ne se replie pas.
    /// </summary>
    private static MeshGeometry3D CreateInnerSphere()
    {
        var mesh = new MeshGeometry3D();
        for (int i = 0; i <= LatitudeSegments; i++)
        {
            double v = (double)i / LatitudeSegments;
            double lat = Math.PI / 2 - v * Math.PI;
            for (int j = 0; j <= LongitudeSegments; j++)
            {
                double u = (double)j / LongitudeSegments;
                double lon = -Math.PI + u * 2 * Math.PI;
                mesh.Positions.Add(new Point3D(
                    SphereRadius * Math.Sin(lon) * Math.Cos(lat),
                    SphereRadius * Math.Sin(lat),
                    -SphereRadius * Math.Cos(lon) * Math.Cos(lat)));
                mesh.TextureCoordinates.Add(new Point(u, v));
            }
        }

        int row = LongitudeSegments + 1;
        for (int i = 0; i < LatitudeSegments; i++)
        {
            for (int j = 0; j < LongitudeSegments; j++)
            {
                int a = i * row + j, b = a + row;
                mesh.TriangleIndices.Add(a);
                mesh.TriangleIndices.Add(b);
                mesh.TriangleIndices.Add(a + 1);
                mesh.TriangleIndices.Add(a + 1);
                mesh.TriangleIndices.Add(b);
                mesh.TriangleIndices.Add(b + 1);
            }
        }
        mesh.Freeze();
        return mesh;
    }
}
