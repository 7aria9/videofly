using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace VideoFly;

/// <summary>Fenêtre principale : contient les vignettes vidéo.</summary>
public partial class MainWindow : Window
{
    private const double DefaultTileWidth = 640;
    private const double DefaultTileHeight = 420;
    private const double CascadeStep = 30;

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly List<VideoTile> _tiles = new();
    private VideoTile? _activeTile;
    private int _zOrder;
    private int _cascadeIndex;
    private string? _sessionFilePath; // dernière session .flyv ouverte ou enregistrée

    public MainWindow()
    {
        InitializeComponent();
        RestoreWindowPlacement();
        UpdateEmptyHint();

        CommandBindings.Add(new CommandBinding(ApplicationCommands.Open, (_, _) => ShowOpenDialog()));
        InputBindings.Add(new KeyBinding(ApplicationCommands.Open, Key.O, ModifierKeys.Control));
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Save, (_, _) => SaveSessionFile()));
        InputBindings.Add(new KeyBinding(ApplicationCommands.Save, Key.S, ModifierKeys.Control));
    }

    // ---------------------------------------------------------------- Ouverture

    /// <summary>Ouvre plusieurs vidéos (arguments de lancement, double-clic dans l'Explorateur).</summary>
    public void OpenFiles(IEnumerable<string> paths, bool bringToFront = false)
    {
        foreach (var path in paths)
            OpenFile(path);

        if (bringToFront)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            // Windows n'autorise pas toujours une application à passer devant : petite astuce.
            Topmost = true;
            Topmost = false;
            Focus();
        }
    }

    /// <summary>Ouvre un fichier vidéo, audio ou une playlist (M3U) dans une nouvelle vignette.</summary>
    /// <param name="resume">Reprendre là où on s'était arrêté (ouverture depuis l'historique).</param>
    public void OpenFile(string path, Point? position = null, bool resume = false)
    {
        if (!File.Exists(path))
        {
            MessageBox.Show(this, $"Fichier introuvable :\n{path}", "VideoFly", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (SessionFile.IsSessionFile(path))
        {
            OpenSessionFile(path);
            return;
        }

        if (MediaFiles.IsPlaylist(path))
        {
            List<string> items;
            try
            {
                items = Playlist.Load(path);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Impossible de lire la playlist :\n{ex.Message}", "VideoFly", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            AddTile(items, position);
            return;
        }

        long resumeAt = resume ? _settings.FindInHistory(path)?.ResumePositionMs ?? 0 : 0;
        AddTile(new[] { path }, position, resumeAt);
    }

    /// <summary>Nouvelle vignette avec une playlist vide, panneau playlist ouvert.</summary>
    private void NewPlaylist_Click(object sender, RoutedEventArgs e) => AddTile(Array.Empty<string>(), null);

    private void OpenPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Ouvrir une playlist", Filter = MediaFiles.PlaylistFilter + "|Tous les fichiers|*.*" };
        if (dialog.ShowDialog(this) == true) OpenFile(dialog.FileName);
    }

    private void AddTile(IEnumerable<string> paths, Point? position, long resumeAtMs = 0, SavedTile? saved = null)
    {
        var tile = new VideoTile(paths, _settings)
        {
            Width = Math.Min(DefaultTileWidth, Math.Max(400, Desktop.ActualWidth)),
            Height = Math.Min(DefaultTileHeight, Math.Max(240, Desktop.ActualHeight)),
        };
        tile.CloseRequested += (_, _) => CloseTile(tile);
        tile.Activated += (_, _) => ActivateTile(tile);
        tile.ManuallyArranged += (_, _) => _settings.AutoLayout = false; // l'utilisateur reprend la main
        tile.LayoutDragMoved += (_, _) => ShowDropTarget(tile);
        tile.LayoutDragDropped += (_, _) => DropTileOnSlot(tile);
        tile.MoveToMainRequested += (_, _) => MoveToMainSlot(tile);
        tile.FullScreenRequested += (_, _) => ToggleFullScreen(tile);
        tile.ItemStarted += path =>
        {
            // Chaque élément lu (vidéo ou audio) rejoint l'historique.
            if (!File.Exists(path)) return;
            _settings.AddToHistory(path);
            _settings.Save();
        };

        Point p = position ?? NextCascadePosition(tile.Width, tile.Height);
        Canvas.SetLeft(tile, Math.Max(0, Math.Min(p.X, Desktop.ActualWidth - tile.Width)));
        Canvas.SetTop(tile, Math.Max(0, Math.Min(p.Y, Desktop.ActualHeight - tile.Height)));

        Desktop.Children.Add(tile);
        _tiles.Add(tile);
        tile.PlayStateChanged += (_, _) => UpdateGlobalPlayPause();
        tile.SetRenderingSuspended(WindowState == WindowState.Minimized);
        if (saved != null)
        {
            tile.ApplySaved(saved);
            if (saved.Width > 0 && saved.Height > 0)
            {
                var area = DesktopArea;
                double w = Math.Min(saved.Width, Math.Max(tile.MinWidth, area.Width));
                double h = Math.Min(saved.Height, Math.Max(tile.MinHeight, area.Height));
                tile.SetBounds(new Rect(Math.Clamp(saved.X, 0, Math.Max(0, area.Width - w)),
                                        Math.Clamp(saved.Y, 0, Math.Max(0, area.Height - h)), w, h));
            }
            if (saved.Maximized) tile.Maximize();
        }
        ActivateTile(tile);
        UpdateEmptyHint();
        ApplyAutoLayout();
        if (saved != null) tile.Start(saved.CurrentIndex, saved.PositionMs);
        else tile.Start(0, resumeAtMs);
    }

    // ---------------------------------------------------------------- Session (vidéos gardées à la fermeture)

    /// <summary>Rouvre les vidéos gardées à la dernière fermeture, à leur place et à leur moment, en pause.</summary>
    public void RestoreSession()
    {
        var session = _settings.Session;
        if (session == null || session.Count == 0) return;
        RestoreTiles(session, _settings.AutoLayout, new Size(_settings.SessionDesktopWidth, _settings.SessionDesktopHeight));
    }

    /// <summary>Recrée les vignettes enregistrées (fichiers disparus ignorés). Renvoie le nombre de vignettes rouvertes.</summary>
    /// <param name="savedDesktop">Taille de la zone à l'enregistrement : si elle diffère, les places sont remises à l'échelle.</param>
    private int RestoreTiles(IEnumerable<SavedTile> session, bool autoLayout, Size savedDesktop)
    {
        int count = 0;
        double sx = savedDesktop.Width > 0 && Desktop.ActualWidth > 0 ? Desktop.ActualWidth / savedDesktop.Width : 1;
        double sy = savedDesktop.Height > 0 && Desktop.ActualHeight > 0 ? Desktop.ActualHeight / savedDesktop.Height : 1;
        _settings.AutoLayout = false; // on replace d'abord chaque vignette où elle était
        foreach (var saved in session)
        {
            var existing = saved.Items.Where(File.Exists).ToList();
            if (existing.Count == 0) continue;
            if (existing.Count != saved.Items.Count)
            {
                // Des fichiers ont disparu : on garde l'élément en cours s'il existe encore, sinon on repart du début.
                string? current = saved.CurrentIndex >= 0 && saved.CurrentIndex < saved.Items.Count ? saved.Items[saved.CurrentIndex] : null;
                int index = current != null ? existing.IndexOf(current) : -1;
                saved.CurrentIndex = Math.Max(0, index);
                if (index < 0) saved.PositionMs = 0;
            }
            if (Math.Abs(sx - 1) > 0.001 || Math.Abs(sy - 1) > 0.001)
            {
                saved.X *= sx;
                saved.Y *= sy;
                saved.Width *= sx;
                saved.Height *= sy;
            }
            AddTile(existing, null, saved: saved);
            count++;
        }
        _settings.AutoLayout = autoLayout;
        ApplyAutoLayout();
        return count;
    }

    // ---------------------------------------------------------------- Fichiers de session (.flyv)

    private void SaveSessionFile_Click(object sender, RoutedEventArgs e) => SaveSessionFile();

    private void OpenSessionFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Ouvrir une session", Filter = SessionFile.Filter + "|Tous les fichiers|*.*" };
        if (dialog.ShowDialog(this) == true) OpenSessionFile(dialog.FileName);
    }

    /// <summary>Enregistre les vignettes ouvertes et la disposition dans un fichier .flyv.</summary>
    private void SaveSessionFile()
    {
        var tiles = _tiles.Where(t => t.Playlist.Items.Count > 0).ToList();
        if (tiles.Count == 0)
        {
            MessageBox.Show(this, "Aucune vidéo ouverte : il n'y a rien à enregistrer.", "VideoFly",
                            MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Enregistrer la session",
            Filter = SessionFile.Filter,
            DefaultExt = SessionFile.Extension,
            AddExtension = true,
            FileName = _sessionFilePath != null ? System.IO.Path.GetFileName(_sessionFilePath) : "Session" + SessionFile.Extension,
            InitialDirectory = _sessionFilePath != null ? System.IO.Path.GetDirectoryName(_sessionFilePath) : null,
        };
        if (dialog.ShowDialog(this) != true) return;

        var file = new SessionFile
        {
            AutoLayout = _settings.AutoLayout,
            LayoutId = _settings.LayoutId,
            DesktopWidth = Desktop.ActualWidth,
            DesktopHeight = Desktop.ActualHeight,
            Tiles = tiles.Select(t => t.ToSaved()).ToList(),
            Window = CurrentWindowPlacement(),
        };
        try
        {
            file.Save(dialog.FileName);
            _sessionFilePath = dialog.FileName;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Impossible d'enregistrer la session :\n{ex.Message}", "VideoFly",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Ouvre une session .flyv : remplace les vignettes ouvertes par celles du fichier (en pause).</summary>
    public void OpenSessionFile(string path)
    {
        SessionFile file;
        try
        {
            file = SessionFile.Load(path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Impossible d'ouvrir la session :\n{ex.Message}", "VideoFly",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        foreach (var tile in _tiles.ToList()) CloseTile(tile);
        // Fenêtre remise à sa place, sur l'écran où la session a été enregistrée (s'il est toujours branché),
        // avant les vignettes : leurs places dépendent de la taille de la zone principale.
        if (file.Window != null && ApplyWindowPlacement(file.Window)) UpdateLayout();
        if (file.LayoutId != null) _settings.LayoutId = file.LayoutId;
        int opened = RestoreTiles(file.Tiles, file.AutoLayout, new Size(file.DesktopWidth, file.DesktopHeight));
        _sessionFilePath = path;

        int missing = file.Tiles.Count - opened;
        if (missing > 0)
            MessageBox.Show(this, missing == 1
                    ? "Une vignette n'a pas pu être rouverte : ses fichiers sont introuvables."
                    : $"{missing} vignettes n'ont pas pu être rouvertes : leurs fichiers sont introuvables.",
                "VideoFly", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>À la fermeture : garder ou non les vidéos ouvertes (demande à l'utilisateur si besoin).</summary>
    /// <returns>false si l'utilisateur annule la fermeture.</returns>
    private bool SaveSessionOnClose()
    {
        var tiles = _tiles.Where(t => t.Playlist.Items.Count > 0).ToList();
        if (tiles.Count == 0)
        {
            _settings.Session = null;
            return true;
        }

        bool keep;
        switch (_settings.OnClose)
        {
            case SessionCloseMode.AlwaysKeep:
                keep = true;
                break;
            case SessionCloseMode.NeverKeep:
                keep = false;
                break;
            default:
                var dialog = new KeepSessionDialog(tiles.Count) { Owner = this };
                if (dialog.ShowDialog() != true) return false; // Annuler : on ne ferme pas
                keep = dialog.Keep;
                if (dialog.Remember) _settings.OnClose = keep ? SessionCloseMode.AlwaysKeep : SessionCloseMode.NeverKeep;
                break;
        }

        // L'ordre des vignettes est celui des places de la disposition : on le conserve.
        _settings.Session = keep ? tiles.Select(t => t.ToSaved()).ToList() : null;
        _settings.SessionDesktopWidth = Desktop.ActualWidth;
        _settings.SessionDesktopHeight = Desktop.ActualHeight;
        return true;
    }

    private Point NextCascadePosition(double width, double height)
    {
        double x = _cascadeIndex * CascadeStep, y = _cascadeIndex * CascadeStep;
        if (x + width > Desktop.ActualWidth || y + height > Desktop.ActualHeight)
        {
            _cascadeIndex = 0;
            x = y = 0;
        }
        _cascadeIndex++;
        return new Point(x, y);
    }

    private void ShowOpenDialog()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Ouvrir",
            Multiselect = true,
            Filter = MediaFiles.OpenFilter,
        };
        if (dialog.ShowDialog(this) == true)
            foreach (var file in dialog.FileNames)
                OpenFile(file);
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        var drop = e.GetPosition(Desktop);
        for (int i = 0; i < files.Length; i++)
            OpenFile(files[i], new Point(drop.X + i * CascadeStep, drop.Y + i * CascadeStep));
    }

    // ---------------------------------------------------------------- Gestion des vignettes

    private void ActivateTile(VideoTile tile)
    {
        Panel.SetZIndex(tile, ++_zOrder);
        if (_activeTile == tile) return;
        _activeTile?.SetActive(false);
        _activeTile = tile;
        tile.SetActive(true);
    }

    private void RememberPosition(VideoTile tile)
    {
        if (tile.FilePath.Length == 0) return;
        var (position, length) = tile.GetPlaybackPosition();
        _settings.UpdatePosition(tile.FilePath, position, length);
    }

    private void CloseTile(VideoTile tile)
    {
        if (tile == _fullScreenTile) ExitFullScreen();
        RememberPosition(tile);
        _settings.Save();
        tile.Shutdown();
        Desktop.Children.Remove(tile);
        _tiles.Remove(tile);
        if (_activeTile == tile)
        {
            _activeTile = null;
            var next = _tiles.OrderByDescending(Panel.GetZIndex).FirstOrDefault();
            if (next != null) ActivateTile(next);
        }
        if (_tiles.Count == 0) _cascadeIndex = 0;
        UpdateEmptyHint();
        UpdateGlobalPlayPause();
        ApplyAutoLayout();
    }

    private void UpdateEmptyHint()
    {
        bool empty = _tiles.Count == 0;
        EmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        // Sans vignette, le Canvas laisse passer les clics vers le bouton « Ouvrir une vidéo ».
        Desktop.IsHitTestVisible = !empty;
    }

    private void Desktop_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        foreach (var tile in _tiles) tile.FitToDesktop();
        ApplyAutoLayout();
    }

    // ---------------------------------------------------------------- Organisation automatique

    private Rect DesktopArea => new(0, 0, Desktop.ActualWidth, Desktop.ActualHeight);

    /// <summary>Vignettes concernées par l'organisation (une vignette agrandie reste agrandie).</summary>
    private List<VideoTile> ArrangeableTiles => _tiles.Where(t => !t.IsMaximized).ToList();

    /// <summary>
    /// Applique une disposition et active l'organisation automatique.
    /// Chaque vignette va à la place la plus proche de l'endroit où elle se trouve :
    /// on peut donc déplacer les vignettes à la main avant de choisir la disposition.
    /// </summary>
    private void ApplyLayout(string id)
    {
        _settings.LayoutId = id;
        _settings.AutoLayout = true;

        var tiles = ArrangeableTiles;
        var layout = TileLayouts.Find(id, tiles.Count, DesktopArea);
        if (layout != null) SetArrangeableOrder(AssignByProximity(tiles, layout.Rects));
        ApplyAutoLayout();
    }

    /// <summary>Associe chaque vignette à une place, la plus proche d'abord (centre à centre).</summary>
    private static List<VideoTile> AssignByProximity(List<VideoTile> tiles, IReadOnlyList<Rect> slots)
    {
        static Point Center(Rect r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
        var pairs = from t in tiles.Select((tile, i) => (tile, i))
                    from s in slots.Select((rect, j) => (rect, j))
                    let tc = Center(t.tile.Bounds)
                    let sc = Center(s.rect)
                    orderby (tc - sc).LengthSquared, t.i
                    select (tile: t.tile, slot: s.j);

        var result = new VideoTile?[slots.Count];
        var used = new HashSet<VideoTile>();
        foreach (var (tile, slot) in pairs)
        {
            if (result[slot] != null || used.Contains(tile)) continue;
            result[slot] = tile;
            used.Add(tile);
        }
        return result.Select(t => t!).ToList();
    }

    /// <summary>Range les vignettes non agrandies dans cet ordre (ordre des places de la disposition).</summary>
    private void SetArrangeableOrder(List<VideoTile> ordered)
    {
        var positions = _tiles.Select((t, i) => (t, i)).Where(x => !x.t.IsMaximized).Select(x => x.i).ToList();
        for (int k = 0; k < positions.Count && k < ordered.Count; k++)
            _tiles[positions[k]] = ordered[k];
    }

    private void SwapTiles(VideoTile a, VideoTile b)
    {
        int ia = _tiles.IndexOf(a), ib = _tiles.IndexOf(b);
        if (ia < 0 || ib < 0 || ia == ib) return;
        (_tiles[ia], _tiles[ib]) = (_tiles[ib], _tiles[ia]);
    }

    /// <summary>Place de la disposition actuelle sous le pointeur, ou -1.</summary>
    private int SlotUnderMouse(out Rect slotRect)
    {
        slotRect = Rect.Empty;
        var tiles = ArrangeableTiles;
        var layout = TileLayouts.Find(_settings.LayoutId, tiles.Count, DesktopArea);
        if (layout == null) return -1;
        var mouse = Mouse.GetPosition(Desktop);
        for (int i = 0; i < layout.Rects.Count; i++)
            if (layout.Rects[i].Contains(mouse))
            {
                slotRect = layout.Rects[i];
                return i;
            }
        return -1;
    }

    private Border? _dropTarget;

    /// <summary>Pendant le glissement d'une vignette, montre la place où elle ira.</summary>
    private void ShowDropTarget(VideoTile tile)
    {
        if (!_settings.AutoLayout) return;
        if (_dropTarget == null)
        {
            _dropTarget = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x33, 0x3D, 0x8B, 0xFF)),
                BorderBrush = (Brush)FindResource("AccentBrush"),
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(10),
                IsHitTestVisible = false,
            };
            Panel.SetZIndex(_dropTarget, int.MaxValue);
            Desktop.Children.Add(_dropTarget);
        }

        if (SlotUnderMouse(out var rect) < 0)
        {
            _dropTarget.Visibility = Visibility.Collapsed;
            return;
        }
        _dropTarget.Visibility = Visibility.Visible;
        Canvas.SetLeft(_dropTarget, rect.X + 4);
        Canvas.SetTop(_dropTarget, rect.Y + 4);
        _dropTarget.Width = Math.Max(0, rect.Width - 8);
        _dropTarget.Height = Math.Max(0, rect.Height - 8);
    }

    /// <summary>Vignette lâchée sur une place : elle échange sa place avec la vignette qui l'occupait.</summary>
    private void DropTileOnSlot(VideoTile tile)
    {
        if (_dropTarget != null) _dropTarget.Visibility = Visibility.Collapsed;
        if (!_settings.AutoLayout) return;

        int slot = SlotUnderMouse(out _);
        var tiles = ArrangeableTiles;
        if (slot >= 0 && slot < tiles.Count) SwapTiles(tile, tiles[slot]);
        ApplyAutoLayout(); // lâchée hors d'une place : elle revient à la sienne
    }

    /// <summary>Met la vignette à la première place (la grande, dans « 1 à gauche… » ou « 1 en haut… »).</summary>
    private void MoveToMainSlot(VideoTile tile)
    {
        var tiles = ArrangeableTiles;
        if (tiles.Count == 0 || tile.IsMaximized) return;
        SwapTiles(tile, tiles[0]);
        if (!_settings.AutoLayout)
        {
            // Pas encore de disposition : on active la dernière choisie (ou « 1 à gauche, le reste à droite »).
            _settings.LayoutId ??= TileLayouts.MainLeft;
            _settings.AutoLayout = true;
        }
        ApplyAutoLayout();
    }

    /// <summary>Si l'organisation automatique est active, replace les vignettes pour remplir toute la fenêtre.</summary>
    private void ApplyAutoLayout()
    {
        if (!_settings.AutoLayout) return;
        var tiles = ArrangeableTiles;
        var layout = TileLayouts.Find(_settings.LayoutId, tiles.Count, DesktopArea);
        if (layout == null) return;
        for (int i = 0; i < tiles.Count; i++)
        {
            tiles[i].ArrangedByLayout = true;
            tiles[i].SetBounds(layout.Rects[i]);
        }
    }

    private void LayoutButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = LayoutButton.ContextMenu!;
        BuildLayoutItems(menu.Items);
        menu.PlacementTarget = LayoutButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void LayoutButton_ContextMenuOpening(object sender, ContextMenuEventArgs e) => BuildLayoutItems(LayoutButton.ContextMenu!.Items);

    private void LayoutMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource == LayoutMenu) BuildLayoutItems(LayoutMenu.Items);
    }

    /// <summary>Propose les dispositions possibles pour le nombre de vignettes ouvertes, avec un aperçu.</summary>
    private void BuildLayoutItems(ItemCollection items)
    {
        items.Clear();
        var tiles = ArrangeableTiles;
        var layouts = TileLayouts.For(tiles.Count, DesktopArea);

        if (layouts.Count == 0)
        {
            items.Add(new MenuItem { Header = "Aucune vignette ouverte", IsEnabled = false });
        }
        else
        {
            var current = _settings.AutoLayout ? TileLayouts.Find(_settings.LayoutId, tiles.Count, DesktopArea) : null;
            foreach (var layout in layouts)
            {
                var item = new MenuItem
                {
                    Header = layout.Name,
                    Icon = CreatePreview(layout, DesktopArea),
                    IsChecked = current?.Id == layout.Id,
                };
                string id = layout.Id;
                item.Click += (_, _) => ApplyLayout(id);
                items.Add(item);
            }
        }

        items.Add(new Separator());
        var auto = new MenuItem
        {
            Header = "Organisation automatique",
            IsCheckable = true,
            IsChecked = _settings.AutoLayout,
            ToolTip = "Réorganise les vignettes à chaque ouverture, fermeture ou changement de taille de la fenêtre",
        };
        auto.Click += (_, _) =>
        {
            _settings.AutoLayout = auto.IsChecked;
            ApplyAutoLayout();
        };
        items.Add(auto);

        var cascade = new MenuItem { Header = "Cascade", IsEnabled = _tiles.Count > 0 };
        cascade.Click += Cascade_Click;
        items.Add(cascade);
    }

    /// <summary>Petit dessin de la disposition, affiché à côté de son nom dans le menu.</summary>
    private static FrameworkElement CreatePreview(TileLayout layout, Rect area)
    {
        const double w = 36, h = 22;
        var canvas = new Canvas { Width = w, Height = h };
        double sx = w / area.Width, sy = h / area.Height;
        var fill = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));
        var stroke = new SolidColorBrush(Color.FromRgb(0x40, 0x40, 0x40));
        foreach (var r in layout.Rects)
        {
            var rect = new Rectangle
            {
                Width = Math.Max(2, r.Width * sx - 1),
                Height = Math.Max(2, r.Height * sy - 1),
                Fill = fill,
                Stroke = stroke,
                StrokeThickness = 1,
            };
            Canvas.SetLeft(rect, r.X * sx);
            Canvas.SetTop(rect, r.Y * sy);
            canvas.Children.Add(rect);
        }
        return canvas;
    }

    /// <summary>Range les vignettes en cascade.</summary>
    private void Cascade_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoLayout = false;
        _cascadeIndex = 0;
        foreach (var tile in _tiles.OrderBy(Panel.GetZIndex))
        {
            var p = NextCascadePosition(DefaultTileWidth, DefaultTileHeight);
            tile.ArrangedByLayout = false;
            tile.SetBounds(new Rect(p.X, p.Y, DefaultTileWidth, DefaultTileHeight));
        }
    }

    // ---------------------------------------------------------------- Menu

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = MenuButton.ContextMenu!;
        menu.PlacementTarget = MenuButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e) => ShowOpenDialog();

    // ---------------------------------------------------------------- Historique

    private void HistoryMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != HistoryMenu) return;

        // Positions à jour pour les vidéos en cours de lecture.
        foreach (var tile in _tiles) RememberPosition(tile);

        HistoryMenu.Items.Clear();
        if (_settings.History.Count == 0)
        {
            HistoryMenu.Items.Add(new MenuItem { Header = "Aucune vidéo récente", IsEnabled = false });
            return;
        }

        foreach (var entry in _settings.History)
        {
            bool exists = File.Exists(entry.Path);
            long resume = entry.ResumePositionMs;
            string detail = !exists ? "fichier introuvable"
                : resume > 0 ? $"reprise à {FormatTime(resume)}" + (entry.LengthMs > 0 ? $" / {FormatTime(entry.LengthMs)}" : "")
                : entry.LastOpened.ToString("dd/MM/yyyy HH:mm");

            var item = new MenuItem
            {
                Header = new TextBlock
                {
                    Inlines =
                    {
                        new System.Windows.Documents.Run(System.IO.Path.GetFileName(entry.Path)),
                        new System.Windows.Documents.Run("   " + detail) { Foreground = Brushes.Gray },
                    },
                },
                ToolTip = entry.Path,
                IsEnabled = exists,
            };
            string path = entry.Path;
            item.Click += (_, _) => OpenFile(path, resume: true);
            HistoryMenu.Items.Add(item);
        }

        HistoryMenu.Items.Add(new Separator());
        var clear = new MenuItem { Header = "Effacer l'historique" };
        clear.Click += (_, _) =>
        {
            _settings.History.Clear();
            _settings.Save();
        };
        HistoryMenu.Items.Add(clear);
    }

    private static string FormatTime(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
    }

    private void CloseAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var tile in _tiles.ToList()) CloseTile(tile);
    }

    private void Quit_Click(object sender, RoutedEventArgs e) => Close();

    private void Options_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OptionsWindow(_settings) { Owner = this };
        if (dialog.ShowDialog() == true)
            _settings.Save();
    }

    // ---------------------------------------------------------------- Barre de titre

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeWindow_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    // ---------------------------------------------------------------- Plein écran

    private VideoTile? _fullScreenTile;
    private WindowState _stateBeforeFullScreen;
    private Rect _boundsBeforeFullScreen;
    private bool _tileWasMaximized;

    private void ToggleFullScreen(VideoTile tile)
    {
        if (_fullScreenTile == null) EnterFullScreen(tile);
        else ExitFullScreen();
    }

    /// <summary>
    /// La vignette occupe tout l'écran où se trouve VideoFly : barre de titre masquée, autres vignettes cachées
    /// (elles continuent de jouer, sans être dessinées). Échap, F11 ou double-clic pour revenir.
    /// </summary>
    private void EnterFullScreen(VideoTile tile)
    {
        if (_fullScreenTile != null || WindowState == WindowState.Minimized) return;

        _stateBeforeFullScreen = WindowState;
        _boundsBeforeFullScreen = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        Rect screen = CurrentMonitorBounds();
        _fullScreenTile = tile; // avant de changer l'état : Window_StateChanged n'applique pas ses marges

        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        SetChrome(captionHeight: 0, resizeBorder: 0);
        TitleRow.Height = new GridLength(0);
        TitleBar.Visibility = Visibility.Collapsed;
        RootBorder.Margin = new Thickness(0);
        RootBorder.BorderThickness = new Thickness(0);
        DesktopHost.Margin = new Thickness(0);
        Left = screen.Left;
        Top = screen.Top;
        Width = screen.Width;
        Height = screen.Height;

        foreach (var other in _tiles.Where(t => t != tile))
        {
            other.Visibility = Visibility.Collapsed;
            other.SetRenderingSuspended(true);
        }
        _tileWasMaximized = tile.IsMaximized;
        tile.SetFullScreen(true);
        tile.Maximize();
        tile.FitToDesktop();
        ActivateTile(tile);
        Activate();
    }

    private void ExitFullScreen()
    {
        var tile = _fullScreenTile;
        if (tile == null) return;
        _fullScreenTile = null;

        SetChrome(captionHeight: 44, resizeBorder: 6);
        TitleRow.Height = new GridLength(44);
        TitleBar.Visibility = Visibility.Visible;
        DesktopHost.Margin = new Thickness(8, 0, 8, 8);

        tile.SetFullScreen(false);
        if (!_tileWasMaximized) tile.Unmaximize();
        foreach (var other in _tiles.Where(t => t != tile))
        {
            other.Visibility = Visibility.Visible;
            other.SetRenderingSuspended(false);
        }

        Left = _boundsBeforeFullScreen.Left;
        Top = _boundsBeforeFullScreen.Top;
        Width = _boundsBeforeFullScreen.Width;
        Height = _boundsBeforeFullScreen.Height;
        if (_stateBeforeFullScreen == WindowState.Maximized) WindowState = WindowState.Maximized;
        Window_StateChanged(this, EventArgs.Empty); // bordure et marges normales
        ApplyAutoLayout();
    }

    /// <summary>Barre de titre et bords de redimensionnement intégrés (désactivés en plein écran).</summary>
    private void SetChrome(double captionHeight, double resizeBorder) =>
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = captionHeight,
            ResizeBorderThickness = new Thickness(resizeBorder),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

    /// <summary>Rectangle (en unités WPF) de l'écran qui contient la plus grande partie de la fenêtre.</summary>
    private Rect CurrentMonitorBounds()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        if (hwnd == IntPtr.Zero || !GetMonitorInfo(MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */), ref info))
            return new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);

        var r = info.Monitor;
        var toDip = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var topLeft = toDip.Transform(new Point(r.Left, r.Top));
        var bottomRight = toDip.Transform(new Point(r.Right, r.Bottom));
        return new Rect(topLeft, bottomRight);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        bool minimized = WindowState == WindowState.Minimized;
        foreach (var tile in _tiles) tile.SetRenderingSuspended(minimized);

        if (_fullScreenTile != null) return; // le plein écran gère lui-même la fenêtre
        bool maximized = WindowState == WindowState.Maximized;
        // Sans cadre Windows, une fenêtre agrandie déborde de l'écran de la largeur de la bordure : on compense.
        var t = SystemParameters.WindowResizeBorderThickness;
        RootBorder.Margin = maximized ? new Thickness(t.Left + 4, t.Top + 4, t.Right + 4, t.Bottom + 4) : new Thickness(0);
        RootBorder.BorderThickness = new Thickness(maximized ? 0 : 1);
        MaximizeWindowButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeWindowButton.ToolTip = maximized ? "Restaurer" : "Agrandir";
    }

    // ---------------------------------------------------------------- Clavier / fermeture

    // ---------------------------------------------------------------- Lecture / pause globale

    /// <summary>Si au moins une vignette joue, on met tout en pause ; sinon on relance tout.</summary>
    private void ToggleAllPlayPause()
    {
        if (_tiles.Count == 0) return;
        if (_tiles.Any(t => t.IsPlaying))
            foreach (var tile in _tiles) tile.Pause();
        else
            foreach (var tile in _tiles) tile.Resume();
    }

    private void GlobalPlayPause_Click(object sender, RoutedEventArgs e) => ToggleAllPlayPause();

    private void UpdateGlobalPlayPause()
    {
        bool anyPlaying = _tiles.Any(t => t.IsPlaying);
        GlobalPlayPauseButton.IsEnabled = _tiles.Count > 0;
        GlobalPlayPauseButton.Content = anyPlaying ? VideoTile.GlyphPause : VideoTile.GlyphPlay;
        GlobalPlayPauseButton.ToolTip = anyPlaying
            ? "Tout mettre en pause (Ctrl+Espace)"
            : "Tout lire (Ctrl+Espace)";
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _fullScreenTile != null)
        {
            ExitFullScreen();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F11 && (_fullScreenTile ?? _activeTile) is { } fsTile)
        {
            ToggleFullScreen(fsTile);
            e.Handled = true;
            return;
        }
        // Vidéo 360° : flèches pour regarder autour, + / − pour zoomer, 0 pour revenir de face.
        if ((Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None && (_fullScreenTile ?? _activeTile) is { Is360: true } vrTile
            && vrTile.Handle360Key(e.Key))
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ToggleAllPlayPause();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && _activeTile != null)
        {
            _activeTile.TogglePlayPause();
            e.Handled = true;
        }
    }

    /// <summary>Remet la fenêtre où elle était (si cet endroit est toujours visible : écran débranché…).</summary>
    private void RestoreWindowPlacement()
    {
        if (_settings.Window is { } w) ApplyWindowPlacement(w);
    }

    /// <summary>
    /// Place la fenêtre (position, taille, agrandie ou non) : elle revient sur le même écran.
    /// Rien n'est fait si cet endroit n'est plus visible (écran débranché…). Vrai si la fenêtre a été placée.
    /// </summary>
    private bool ApplyWindowPlacement(WindowPlacement w)
    {
        if (w.Width < MinWidth || w.Height < MinHeight) return false;
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                              SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var bounds = new Rect(w.Left, w.Top, w.Width, w.Height);
        if (!screen.IntersectsWith(bounds) || Rect.Intersect(screen, bounds).Width < 100) return false;
        ExitFullScreen();
        WindowStartupLocation = WindowStartupLocation.Manual;
        // Une fenêtre agrandie ne se déplace pas : on la remet en taille normale, on la déplace, puis on l'agrandit
        // (elle s'agrandit alors sur l'écran où elle se trouve).
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        Left = w.Left;
        Top = w.Top;
        Width = w.Width;
        Height = w.Height;
        if (w.Maximized)
        {
            WindowState = WindowState.Maximized;
            Window_StateChanged(this, EventArgs.Empty); // marges de la fenêtre agrandie sans cadre
        }
        return true;
    }

    private void SaveWindowPlacement()
    {
        if (CurrentWindowPlacement() is { } placement) _settings.Window = placement;
    }

    /// <summary>Place actuelle de la fenêtre (taille « normale » si elle est agrandie ; celle d'avant le plein écran).</summary>
    private WindowPlacement? CurrentWindowPlacement()
    {
        bool fullScreen = _fullScreenTile != null;
        var state = fullScreen ? _stateBeforeFullScreen : WindowState;
        var r = fullScreen ? _boundsBeforeFullScreen
              : WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (r.IsEmpty || r.Width <= 0) return null;
        return new WindowPlacement
        {
            Left = r.Left,
            Top = r.Top,
            Width = r.Width,
            Height = r.Height,
            Maximized = state == WindowState.Maximized,
        };
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        ExitFullScreen(); // on enregistre la fenêtre et les vignettes telles qu'hors plein écran
        if (!SaveSessionOnClose())
        {
            e.Cancel = true;
            return;
        }
        SaveWindowPlacement();
        foreach (var tile in _tiles) RememberPosition(tile);
        _settings.Save();
        foreach (var tile in _tiles.ToList()) tile.Shutdown();
        _tiles.Clear();
    }
}
