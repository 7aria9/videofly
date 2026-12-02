using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace VideoFly;

/// <summary>Disposition des images d'une vidéo 360° : une seule (mono) ou une par œil.</summary>
public enum Stereo360Layout { Mono, TopBottom, SideBySide }

/// <summary>
/// Format d'une vidéo VR : étendue (360° tout autour, ou 180° devant soi, « VR180 ») et images par œil.
/// Pour les vidéos stéréo (3D), seule l'image de l'œil gauche est affichée.
/// </summary>
public enum VrFormat
{
    /// <summary>360°, une seule image (2:1).</summary>
    Mono360,
    /// <summary>360° 3D, une image par œil l'une au-dessus de l'autre (carré).</summary>
    TopBottom360,
    /// <summary>360° 3D, une image par œil côte à côte (4:1).</summary>
    SideBySide360,
    /// <summary>VR180 3D, une image par œil côte à côte (2:1) : le format le plus courant des vidéos « VR ».</summary>
    SideBySide180,
    /// <summary>180°, une seule image (1:1).</summary>
    Mono180,
}

/// <summary>
/// Affichage d'une vidéo 360° (projection équirectangulaire) : l'image est plaquée à l'intérieur d'une sphère
/// et la caméra, placée au centre, regarde dans la direction choisie.
/// <list type="bullet">
/// <item>souris : cliquer-glisser pour regarder autour ; molette pour zoomer (Ctrl + molette : volume) ;</item>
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
    // Au-delà du champ de vision maximal, dézoomer recule la caméra (en rayons de sphère) : en 180°, on voit alors
    // toute la demi-sphère filmée, avec du noir autour ; en 360°, on reste à l'intérieur de la sphère.
    private const double MaxBackOff180 = 2.2;
    private const double MaxBackOff360 = 0.75;
    private const double BackOffPerZoomStep = 1.0; // pour un facteur de zoom de 1,1 : recul de 0,1 rayon
    private const double MaxPitch = 89;
    private const double SphereRadius = 10;
    private const int LongitudeSegments = 96;
    private const int LatitudeSegments = 48;

    private static readonly MeshGeometry3D SphereMesh = CreateInnerSphere(360);
    private static readonly MeshGeometry3D HemisphereMesh = CreateInnerSphere(180);

    private readonly PerspectiveCamera _camera;
    private readonly ImageBrush _brush;
    private readonly GeometryModel3D _model;
    private double _yaw, _pitch, _fov = DefaultFov;
    private double _backOff; // recul de la caméra, en rayons de sphère (0 = au centre)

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
            FarPlaneDistance = SphereRadius * 6, // caméra reculée : la sphère reste entière
        };
        Camera = _camera;

        _brush = new ImageBrush { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(_brush, BitmapScalingMode.Linear);
        var material = new DiffuseMaterial(_brush);

        // On voit la sphère de l'intérieur : la même matière des deux côtés évite de se soucier du sens des triangles.
        // Lumière ambiante blanche : l'image garde exactement ses couleurs.
        var group = new Model3DGroup();
        group.Children.Add(new AmbientLight(Colors.White));
        _model = new GeometryModel3D(SphereMesh, material) { BackMaterial = material };
        group.Children.Add(_model);
        Children.Add(new ModelVisual3D { Content = group });

        UpdateCamera();
    }

    /// <summary>Image équirectangulaire (le bitmap mis à jour par le lecteur).</summary>
    public ImageSource? Source
    {
        get => _brush.ImageSource;
        set => _brush.ImageSource = value;
    }

    /// <summary>Format de la vidéo : sphère entière ou demi-sphère, et partie de l'image utilisée (œil gauche).</summary>
    public VrFormat Format
    {
        get => _format;
        set
        {
            _format = value;
            _model.Geometry = Is180 ? HemisphereMesh : SphereMesh;
            _brush.Viewbox = value switch
            {
                VrFormat.TopBottom360 => new Rect(0, 0, 1, 0.5),
                VrFormat.SideBySide360 or VrFormat.SideBySide180 => new Rect(0, 0, 0.5, 1),
                _ => new Rect(0, 0, 1, 1),
            };
            _backOff = Math.Min(_backOff, MaxBackOff);
            SetView(_yaw, _pitch, _fov); // en 180°, le regard reste dans la moitié filmée
        }
    }

    private VrFormat _format;

    private double MaxBackOff => Is180 ? MaxBackOff180 : MaxBackOff360;

    private bool Is180 => _format is VrFormat.SideBySide180 or VrFormat.Mono180;

    /// <summary>Direction horizontale du regard, en degrés (0 = centre de l'image, positif vers la droite).</summary>
    public double Yaw => _yaw;

    /// <summary>Direction verticale du regard, en degrés (positif vers le haut).</summary>
    public double Pitch => _pitch;

    /// <summary>Champ de vision horizontal, en degrés.</summary>
    public double FieldOfView => _fov;

    /// <summary>Recul de la caméra (dézoom au-delà du champ maximal), en rayons de sphère.</summary>
    public double BackOff => _backOff;

    /// <summary>Remet une vue enregistrée (session) : direction, champ de vision et recul.</summary>
    public void RestoreView(double yaw, double pitch, double fov, double backOff)
    {
        _backOff = Math.Clamp(backOff, 0, MaxBackOff);
        SetView(yaw, pitch, fov <= 0 ? DefaultFov : fov);
    }

    public void SetView(double yaw, double pitch, double fov)
    {
        _yaw = NormalizeYaw(yaw);
        if (Is180) _yaw = Math.Clamp(_yaw, -90, 90); // derrière, il n'y a rien de filmé
        _pitch = Math.Clamp(pitch, -MaxPitch, MaxPitch);
        _fov = Math.Clamp(fov, MinFov, MaxFov);
        UpdateCamera();
    }

    /// <summary>Regard de face, zoom par défaut.</summary>
    public void ResetView()
    {
        _backOff = 0;
        SetView(0, 0, DefaultFov);
    }

    private void Rotate(double deltaYaw, double deltaPitch) => SetView(_yaw + deltaYaw, _pitch + deltaPitch, _fov);

    /// <summary>
    /// Zoom (facteur &lt; 1 : zoomer, &gt; 1 : dézoomer). On élargit d'abord le champ de vision jusqu'à son maximum,
    /// puis on recule la caméra pour dézoomer encore ; en zoomant, on revient d'abord au centre.
    /// </summary>
    private void Zoom(double factor)
    {
        if (factor <= 0) return;
        if (factor > 1)
        {
            if (_fov < MaxFov - 0.01) _fov = Math.Min(MaxFov, _fov * factor);
            else _backOff = Math.Min(MaxBackOff, _backOff + (factor - 1) * BackOffPerZoomStep);
        }
        else if (factor < 1)
        {
            if (_backOff > 0) _backOff = Math.Max(0, _backOff - (1 / factor - 1) * BackOffPerZoomStep);
            else _fov = Math.Max(MinFov, _fov * factor);
        }
        UpdateCamera();
    }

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
        var look = new Vector3D(
            Math.Sin(yaw) * Math.Cos(pitch),
            Math.Sin(pitch),
            -Math.Cos(yaw) * Math.Cos(pitch));
        _camera.LookDirection = look;
        _camera.Position = (Point3D)(-look * _backOff * SphereRadius); // dézoom au-delà du champ maximal : on recule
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
        // Molette : zoom. Ctrl + molette laisse passer au réglage du volume de la vignette
        // (la molette sur les commandes du bas ou sur le curseur de volume règle aussi le volume).
        if (Keyboard.Modifiers == ModifierKeys.Control) return;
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
        SetView(_yaw - d.Translation.X * k, _pitch + d.Translation.Y * k, _fov);
        if (scale > 0.01 && Math.Abs(scale - 1) > 0.0001) Zoom(1 / scale); // écarter les doigts = zoomer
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
    /// Sphère (360°) ou demi-sphère avant (180°) texturée en équirectangulaire : u = 0..1 couvre la longitude
    /// de −étendue/2 à +étendue/2 (0,5 = devant, axe −Z), v = 0..1 du pôle nord au pôle sud.
    /// En 360°, la colonne de la couture est dédoublée pour que la texture ne se replie pas.
    /// </summary>
    private static MeshGeometry3D CreateInnerSphere(double extentDegrees)
    {
        double extent = extentDegrees * Math.PI / 180;
        var mesh = new MeshGeometry3D();
        for (int i = 0; i <= LatitudeSegments; i++)
        {
            double v = (double)i / LatitudeSegments;
            double lat = Math.PI / 2 - v * Math.PI;
            for (int j = 0; j <= LongitudeSegments; j++)
            {
                double u = (double)j / LongitudeSegments;
                double lon = (u - 0.5) * extent;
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
