using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal enum GameAssetKind { Sprite, Icon, Texture, Concept, Blockout }

internal partial class AssetMediaView : UserControl
{
    private readonly Func<GameAssetKind, string, IProgress<GenerationProgress>, CancellationToken, Task<string>> image;
    private readonly Func<string, CancellationToken, Task<BlockoutAsset>> mesh;
    private CancellationTokenSource? job;
    private Task operation = Task.CompletedTask;
    private string? imagePath;
    private BlockoutAsset? asset;
    private Point3D center;
    private double radius;

    internal AssetMediaView(Func<GameAssetKind, string, IProgress<GenerationProgress>, CancellationToken, Task<string>> image,
        Func<string, CancellationToken, Task<BlockoutAsset>> mesh)
    {
        this.image = image;
        this.mesh = mesh;
        InitializeComponent();
    }

    internal bool CancelJob()
    {
        if (job is null)
            return false;
        job.Cancel();
        return true;
    }

    internal Task StopAsync()
    {
        CancelJob();
        return operation;
    }

    private void Type_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (AssetHint is null)
            return;
        AssetHint.Text = (GameAssetKind)AssetType.SelectedIndex == GameAssetKind.Blockout
            ? "Uses the selected chat model to arrange colored primitive meshes for GLB export."
            : "Generates a 1024 × 1024 PNG using the local image pack.";
    }

    private async void Generate_Click(object sender, RoutedEventArgs e) =>
        await GenerateAsync((GameAssetKind)AssetType.SelectedIndex, AssetDescription.Text.Trim());

    internal Task GenerateAsync(GameAssetKind type, string description)
    {
        if (job is not null)
            return operation;
        if (description.Length == 0)
        {
            AssetStatus.Text = "Describe the asset to generate.";
            return Task.CompletedTask;
        }
        var stop = new CancellationTokenSource();
        job = stop;
        AssetFields.IsEnabled = ExportAsset.IsEnabled = false;
        StopAsset.IsEnabled = true;
        AssetStatus.Text = "Generating asset…";
        AssetJobProgress.Value = 0;
        AssetJobProgress.IsIndeterminate = true;
        AssetJobProgress.Visibility = Visibility.Visible;
        operation = RunAsync();
        return operation;

        async Task RunAsync()
        {
            await Task.Yield();
            try
            {
                if (type == GameAssetKind.Blockout)
                {
                    var result = await mesh(description, stop.Token);
                    ShowBlockout(result);
                    asset = result;
                    imagePath = null;
                    AssetImage.Visibility = Visibility.Collapsed;
                    AssetMeshPanel.Visibility = Visibility.Visible;
                    AssetStatus.Text = $"{result.Parts.Count} editable mesh part(s) ready to export · 100%";
                }
                else
                {
                    var progress = new Progress<GenerationProgress>(update =>
                    {
                        if (job != stop || stop.IsCancellationRequested)
                            return;
                        AssetStatus.Text = update.ToString();
                        AssetJobProgress.IsIndeterminate = update.Percentage is null;
                        AssetJobProgress.Value = update.Percentage ?? 0;
                    });
                    var result = await image(type, description, progress, stop.Token);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.UriSource = new Uri(result, UriKind.Absolute);
                    bitmap.EndInit();
                    bitmap.Freeze();
                    AssetImage.Source = bitmap;
                    imagePath = result;
                    asset = null;
                    AssetMeshPanel.Visibility = Visibility.Collapsed;
                    AssetImage.Visibility = Visibility.Visible;
                    AssetStatus.Text = "PNG ready to export · 100%";
                }
                ExportAsset.Visibility = Visibility.Visible;
                ExportAsset.Content = asset is null ? "Export PNG…" : "Export GLB…";
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { AssetStatus.Text = "Stopped."; }
            catch (Exception error) when (ProjectResearchView.IsProjectError(error) ||
                error is TimeoutException or System.ComponentModel.Win32Exception)
            {
                AssetStatus.Text = error.Message;
            }
            finally
            {
                job = null;
                stop.Dispose();
                AssetFields.IsEnabled = ExportAsset.IsEnabled = true;
                StopAsset.IsEnabled = false;
                AssetJobProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ShowBlockout(BlockoutAsset result)
    {
        var display = new Model3DGroup();
        display.Children.Add(new AmbientLight(Color.FromRgb(150, 150, 154)));
        display.Children.Add(new DirectionalLight(Colors.White, new Vector3D(-2, -3, -3)));
        var bounds = Rect3D.Empty;
        foreach (var part in result.Parts)
        {
            var geometry = new MeshGeometry3D();
            foreach (var vertex in BlockoutAsset.Triangles(part))
            {
                var point = vertex + part.Position;
                geometry.Positions.Add(new Point3D(point.X, point.Y, point.Z));
            }
            bounds.Union(geometry.Bounds);
            var material = new DiffuseMaterial(new SolidColorBrush((Color)ColorConverter.ConvertFromString(part.Color)));
            display.Children.Add(new GeometryModel3D(geometry, material));
        }
        center = new(bounds.X + bounds.SizeX / 2, bounds.Y + bounds.SizeY / 2, bounds.Z + bounds.SizeZ / 2);
        radius = Math.Max(0.1, new Vector3D(bounds.SizeX, bounds.SizeY, bounds.SizeZ).Length);
        AssetScene.Content = display;
        UpdateOrbit();
    }

    private void Orbit_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (radius > 0)
            UpdateOrbit();
    }

    private void UpdateOrbit()
    {
        var radians = AssetOrbit.Value * Math.PI / 180;
        var direction = new Vector3D(Math.Sin(radians), 0.64, Math.Cos(radians));
        direction.Normalize();
        var offset = direction * radius * 1.9;
        AssetCamera.Position = center + offset;
        AssetCamera.LookDirection = -offset;
        AssetCamera.UpDirection = new Vector3D(0, 1, 0);
        AssetCamera.NearPlaneDistance = radius / 200;
        AssetCamera.FarPlaneDistance = radius * 6;
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => CancelJob();

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var selected = asset;
        var file = imagePath;
        if (selected is null && file is null)
            return;
        var extension = selected is null ? ".png" : ".glb";
        var dialog = new SaveFileDialog
        {
            Title = "Export game asset", FileName = selected is null ? "Game asset" : "3D blockout", DefaultExt = extension,
            Filter = selected is null ? "PNG image (*.png)|*.png" : "glTF binary (*.glb)|*.glb"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        try
        {
            if (!Path.GetExtension(dialog.FileName).Equals(extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Save with the {extension} extension.");
            if (selected is not null)
                selected.ExportGlb(dialog.FileName);
            else if (!Path.GetFullPath(dialog.FileName).Equals(file, StringComparison.OrdinalIgnoreCase))
                File.Copy(file!, dialog.FileName, overwrite: true);
            AssetStatus.Text = $"Saved {Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error)) { AssetStatus.Text = error.Message; }
    }
}

