using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace AirMouseApp.Controls;

public partial class Mouse3DView : UserControl
{
    private readonly AxisAngleRotation3D _rollRot = new(new Vector3D(0, 0, -1), 0);
    private readonly AxisAngleRotation3D _pitchRot = new(new Vector3D(1, 0, 0), 0);
    private readonly AxisAngleRotation3D _yawRot = new(new Vector3D(0, 1, 0), 0);

    private DiffuseMaterial _canopyMat = null!;
    private EmissiveMaterial _laserEmissive = null!;

    private float _rawYaw;
    private float _yawOffset;
    private bool _liveActive;

    public Mouse3DView()
    {
        InitializeComponent();
        BuildReferenceGrid();
        BuildGyroPointerModel();

        CompositionTarget.Rendering += OnRenderFrame;
        Unloaded += (_, _) => CompositionTarget.Rendering -= OnRenderFrame;
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        if (_liveActive) return;

        double t = Environment.TickCount64 / 1000.0;
        double pitch = 8.0 * Math.Sin(t * 1.1);
        double roll = 12.0 * Math.Sin(t * 0.8);
        double yaw = 18.0 * Math.Sin(t * 0.6);

        _pitchRot.Angle = pitch;
        _rollRot.Angle = roll;
        _yawRot.Angle = -yaw;

        PitchHud.Text = $"Pitch {pitch:+0.0;-0.0;0.0}°";
        RollHud.Text = $"Roll {roll:+0.0;-0.0;0.0}°";
        YawHud.Text = $"Yaw {yaw:+0.0;-0.0;0.0}°";
    }

    public void SetLiveMode(bool active, bool hasTelemetry)
    {
        _liveActive = active && hasTelemetry;
        if (_liveActive)
        {
            StreamPill.Background = new SolidColorBrush(Color.FromRgb(0x13, 0x33, 0x24));
            StreamText.Text = "Live 3D IMU";
            StreamText.Foreground = new SolidColorBrush(Color.FromRgb(0x2E, 0xCC, 0x71));
        }
        else if (active)
        {
            StreamPill.Background = new SolidColorBrush(Color.FromRgb(0x26, 0x21, 0x16));
            StreamText.Text = "HID Connected (Flash v2.2 for 3D)";
            StreamText.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
        }
        else
        {
            StreamPill.Background = new SolidColorBrush(Color.FromRgb(0x16, 0x20, 0x33));
            StreamText.Text = "Idle Preview";
            StreamText.Foreground = new SolidColorBrush(Color.FromRgb(0x8B, 0x9A, 0xB5));
        }
    }

    public void UpdateOrientation(float pitchDeg, float rollDeg, float yawDeg, bool clutchHeld, byte btnMask)
    {
        _liveActive = true;
        _rawYaw = yawDeg;
        float relYaw = Math.Clamp(yawDeg - _yawOffset, -85f, 85f);

        _pitchRot.Angle = pitchDeg;
        _rollRot.Angle = rollDeg;
        _yawRot.Angle = -relYaw;

        PitchHud.Text = $"Pitch {pitchDeg:+0.0;-0.0;0.0}°";
        RollHud.Text = $"Roll {rollDeg:+0.0;-0.0;0.0}°";
        YawHud.Text = $"Yaw {relYaw:+0.0;-0.0;0.0}°";

        _canopyMat.Brush = btnMask != 0
            ? new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8))
            : new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));
        _laserEmissive.Brush = clutchHeld
            ? new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B))
            : new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
    }

    private void CenterBtn_Click(object sender, RoutedEventArgs e)
    {
        _yawOffset = _rawYaw;
    }

    public void ResetYawOffset() => _yawOffset = 0;

    private void BuildReferenceGrid()
    {
        var group = new Model3DGroup();
        var gridMat = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B)));
        var fwdMat = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)));
        var xAxisMat = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0xFB, 0x92, 0x3C)));

        const double y = -1.35;
        for (int i = -4; i <= 4; i++)
        {
            double p = i * 0.9;
            group.Children.Add(MakeBox(0, y, p, 7.2, 0.018, 0.022, i == 0 ? xAxisMat : gridMat));
            group.Children.Add(MakeBox(p, y, 0, 0.022, 0.018, 7.2, i == 0 ? fwdMat : gridMat));
        }

        // Circular horizon ring around the floor reference
        var ringMat = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x2B, 0x3B, 0x56)));
        const int segs = 36;
        const double r = 2.6;
        for (int i = 0; i < segs; i++)
        {
            double a0 = (i * 2.0 * Math.PI) / segs;
            double a1 = ((i + 1) * 2.0 * Math.PI) / segs;
            var p0 = new Point3D(r * Math.Cos(a0), y, r * Math.Sin(a0));
            var p1 = new Point3D(r * Math.Cos(a1), y, r * Math.Sin(a1));
            var p2 = new Point3D((r + 0.06) * Math.Cos(a1), y, (r + 0.06) * Math.Sin(a1));
            var p3 = new Point3D((r + 0.06) * Math.Cos(a0), y, (r + 0.06) * Math.Sin(a0));
            group.Children.Add(MakeQuad(p0, p1, p2, p3, ringMat));
        }

        GridVisual.Content = group;
    }

    private void BuildGyroPointerModel()
    {
        // High-contrast materials with crisp flat-shaded per-face normals
        var hullTopMat = new MaterialGroup();
        hullTopMat.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0))));
        hullTopMat.Children.Add(new SpecularMaterial(Brushes.White, 50));

        var hullBottomMat = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B)));
        _canopyMat = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)));

        var leftWingMat = new MaterialGroup();
        leftWingMat.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0xFB, 0x92, 0x3C)))); // Orange Left
        leftWingMat.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(0x45, 0x1A, 0x03))));

        var rightWingMat = new MaterialGroup();
        rightWingMat.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)))); // Cyan Right
        rightWingMat.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(0x08, 0x2F, 0x49))));

        var tailMat = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99))); // Emerald Vertical Tail

        var laserMat = new MaterialGroup();
        laserMat.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8))));
        _laserEmissive = new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)));
        laserMat.Children.Add(_laserEmissive);

        var group = new Model3DGroup();

        // Central fuselage spine (bright top, dark belly so inverted roll is instant to spot)
        group.Children.Add(MakeBox(0,  0.08, 0.25, 0.56, 0.14, 2.1, hullTopMat));
        group.Children.Add(MakeBox(0, -0.06, 0.25, 0.56, 0.14, 2.1, hullBottomMat));

        // Raised cockpit / button indicator canopy on top
        group.Children.Add(MakeBox(0, 0.22, -0.15, 0.34, 0.14, 0.95, _canopyMat));

        // Pointed Arrowhead Nose (pyramid wedge pointing strictly forward to -Z)
        var noseTip  = new Point3D(0, 0.02, -1.75);
        var nTopL    = new Point3D(-0.34, 0.14, -0.75);
        var nTopR    = new Point3D( 0.34, 0.14, -0.75);
        var nBotL    = new Point3D(-0.34,-0.12, -0.75);
        var nBotR    = new Point3D( 0.34,-0.12, -0.75);
        group.Children.Add(MakeTri(noseTip, nTopR, nTopL, hullTopMat));
        group.Children.Add(MakeTri(noseTip, nBotL, nBotR, hullBottomMat));
        group.Children.Add(MakeTri(noseTip, nTopL, nBotL, leftWingMat));
        group.Children.Add(MakeTri(noseTip, nBotR, nTopR, rightWingMat));
        group.Children.Add(MakeQuad(nTopL, nTopR, nBotR, nBotL, hullBottomMat));

        // Swept Left Wing (Orange - Port)
        group.Children.Add(MakeWedge(
            new Point3D(-0.26, 0.05, -0.65),
            new Point3D(-1.65, 0.05,  0.75),
            new Point3D(-1.65, 0.05,  1.15),
            new Point3D(-0.26, 0.05,  1.15),
            0.10, leftWingMat));

        // Swept Right Wing (Cyan - Starboard)
        group.Children.Add(MakeWedge(
            new Point3D( 0.26, 0.05, -0.65),
            new Point3D( 0.26, 0.05,  1.15),
            new Point3D( 1.65, 0.05,  1.15),
            new Point3D( 1.65, 0.05,  0.75),
            0.10, rightWingMat));

        // Vertical Tail Stabilizer Fin (makes Yaw turning unmistakable)
        group.Children.Add(MakeBox(0, 0.45, 0.95, 0.08, 0.62, 0.65, tailMat));

        // Glowing Pointing Laser Beam & Target Dot straight ahead (-Z)
        group.Children.Add(MakeBox(0, 0.02, -3.05, 0.055, 0.055, 2.55, laserMat));
        group.Children.Add(MakeBox(0, 0.02, -4.38, 0.16, 0.16, 0.10, laserMat));

        var transform = new Transform3DGroup();
        transform.Children.Add(new RotateTransform3D(_rollRot));
        transform.Children.Add(new RotateTransform3D(_pitchRot));
        transform.Children.Add(new RotateTransform3D(_yawRot));
        group.Transform = transform;

        PointerVisual.Content = group;
    }

    // Separate-vertex box so each face gets crisp flat normals (no smeared lighting!)
    private static GeometryModel3D MakeBox(double cx, double cy, double cz, double sx, double sy, double sz, Material mat)
    {
        double hx = sx * 0.5, hy = sy * 0.5, hz = sz * 0.5;
        var p0 = new Point3D(cx - hx, cy - hy, cz + hz);
        var p1 = new Point3D(cx + hx, cy - hy, cz + hz);
        var p2 = new Point3D(cx + hx, cy + hy, cz + hz);
        var p3 = new Point3D(cx - hx, cy + hy, cz + hz);
        var p4 = new Point3D(cx - hx, cy - hy, cz - hz);
        var p5 = new Point3D(cx + hx, cy - hy, cz - hz);
        var p6 = new Point3D(cx + hx, cy + hy, cz - hz);
        var p7 = new Point3D(cx - hx, cy + hy, cz - hz);

        var mesh = new MeshGeometry3D();
        AddQuad(mesh, p0, p1, p2, p3); // +Z
        AddQuad(mesh, p5, p4, p7, p6); // -Z
        AddQuad(mesh, p4, p0, p3, p7); // -X
        AddQuad(mesh, p1, p5, p6, p2); // +X
        AddQuad(mesh, p3, p2, p6, p7); // +Y
        AddQuad(mesh, p4, p5, p1, p0); // -Y
        return new GeometryModel3D(mesh, mat);
    }

    private static GeometryModel3D MakeWedge(Point3D a, Point3D b, Point3D c, Point3D d, double thickness, Material mat)
    {
        double h = thickness * 0.5;
        var tA = new Point3D(a.X, a.Y + h, a.Z);
        var tB = new Point3D(b.X, b.Y + h, b.Z);
        var tC = new Point3D(c.X, c.Y + h, c.Z);
        var tD = new Point3D(d.X, d.Y + h, d.Z);
        var bA = new Point3D(a.X, a.Y - h, a.Z);
        var bB = new Point3D(b.X, b.Y - h, b.Z);
        var bC = new Point3D(c.X, c.Y - h, c.Z);
        var bD = new Point3D(d.X, d.Y - h, d.Z);

        var mesh = new MeshGeometry3D();
        AddQuad(mesh, tA, tD, tC, tB); // Top
        AddQuad(mesh, bA, bB, bC, bD); // Bottom
        AddQuad(mesh, tA, tB, bB, bA); // Leading edge
        AddQuad(mesh, tB, tC, bC, bB); // Tip
        AddQuad(mesh, tC, tD, bD, bC); // Trailing edge
        AddQuad(mesh, tD, tA, bA, bD); // Root
        return new GeometryModel3D(mesh, mat);
    }

    private static GeometryModel3D MakeTri(Point3D a, Point3D b, Point3D c, Material mat)
    {
        var mesh = new MeshGeometry3D();
        mesh.Positions.Add(a);
        mesh.Positions.Add(b);
        mesh.Positions.Add(c);
        mesh.TriangleIndices.Add(0);
        mesh.TriangleIndices.Add(1);
        mesh.TriangleIndices.Add(2);
        return new GeometryModel3D(mesh, mat);
    }

    private static GeometryModel3D MakeQuad(Point3D a, Point3D b, Point3D c, Point3D d, Material mat)
    {
        var mesh = new MeshGeometry3D();
        AddQuad(mesh, a, b, c, d);
        return new GeometryModel3D(mesh, mat);
    }

    private static void AddQuad(MeshGeometry3D mesh, Point3D a, Point3D b, Point3D c, Point3D d)
    {
        int i = mesh.Positions.Count;
        mesh.Positions.Add(a);
        mesh.Positions.Add(b);
        mesh.Positions.Add(c);
        mesh.Positions.Add(d);
        mesh.TriangleIndices.Add(i);
        mesh.TriangleIndices.Add(i + 1);
        mesh.TriangleIndices.Add(i + 2);
        mesh.TriangleIndices.Add(i);
        mesh.TriangleIndices.Add(i + 2);
        mesh.TriangleIndices.Add(i + 3);
    }
}
