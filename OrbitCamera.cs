using System;
using Godot;

/// <summary>
/// Orbit camera that doubles as a chase camera. Hold the rotate button and drag to orbit, use the
/// wheel to zoom, hold the pan button and drag to slide the orbit centre.
///
/// With <see cref="ChaseMode"/> on it becomes a racing-game chase cam: the yaw is measured relative
/// to the CAR's heading rather than the world, so it swings round behind the car as it turns, with
/// the lag set by <see cref="ChaseSpeed"/>. The player can still drag to look around; that drag is
/// kept as an offset FROM the car's heading (not as an absolute world angle), so it survives the car
/// turning underneath it and then decays back to straight-behind after a pause.
///
/// This is a viewer, not part of the vehicle simulation: nothing here touches Vehicle or Wheel.
/// Place it as a sibling of the car (not a child), or the car's rotation will spin the camera too.
/// </summary>
[GlobalClass]
public partial class OrbitCamera : Camera3D
{
    /// <summary>What the camera orbits. Leave empty to orbit the camera's own start position.</summary>
    [Export] public Node3D Target;

    /// <summary>Track the target's live position. Off means it orbits a fixed point.</summary>
    [Export] public bool FollowTarget = true;

    [ExportGroup("Orbit")]
    [Export] public float Distance = 7f;
    [Export] public float MinDistance = 1f;
    [Export] public float MaxDistance = 200f;

    /// <summary>
    /// Rotation about the world Y axis, in degrees. In chase mode this is rewritten every tick
    /// from the car's heading plus the player's look-around offset, so the value here is only the
    /// starting angle.
    /// </summary>
    [Export] public float YawDeg = 25f;

    /// <summary>Elevation above the horizon in degrees. Positive is above, looking down.</summary>
    [Export] public float PitchDeg = 12f;
    [Export] public float MinPitchDeg = -85f;
    [Export] public float MaxPitchDeg = 85f;

    [ExportGroup("Input")]
    [Export] public MouseButton RotateButton = MouseButton.Right;
    [Export] public MouseButton PanButton = MouseButton.Middle;

    /// <summary>Degrees of orbit per pixel dragged.</summary>
    [Export] public float RotateSensitivity = 0.3f;

    /// <summary>Fraction of the distance gained or lost per wheel notch.</summary>
    [Export(PropertyHint.Range, "0.01,0.9")] public float ZoomStep = 0.12f;

    /// <summary>Pan speed as a fraction of the current distance, so it feels the same at any zoom.</summary>
    [Export] public float PanSensitivity = 0.0025f;

    [ExportGroup("Gamepad")]
    /// <summary>Right analog stick orbits the camera (any connected pad; the largest deflection wins).</summary>
    [Export] public bool UseGamepad = true;

    /// <summary>Degrees per second of yaw at full stick deflection.</summary>
    [Export] public float StickYawSpeed = 150f;

    /// <summary>Degrees per second of pitch at full stick deflection.</summary>
    [Export] public float StickPitchSpeed = 80f;

    /// <summary>Radial deadzone; the stick range above it is rescaled to 0..1.</summary>
    [Export(PropertyHint.Range, "0,0.9")] public float StickDeadzone = 0.2f;

    /// <summary>
    /// Response exponent. Above 1 gives fine control near the centre and full speed at the edge.
    /// </summary>
    [Export] public float StickCurve = 1.6f;

    /// <summary>Off: stick up looks up (camera drops). On: stick up raises the camera.</summary>
    [Export] public bool InvertStickY = false;

    [ExportGroup("Following")]
    /// <summary>How fast the orbit centre catches up to a moving target. 0 snaps instantly.</summary>
    [Export] public float FollowSpeed = 12f;

    [ExportGroup("Chase")]
    /// <summary>
    /// Keep the camera behind the car by measuring yaw relative to the car's heading. Off = orbit
    /// the world as before.
    /// </summary>
    [Export] public bool ChaseMode = true;

    /// <summary>
    /// How fast the camera swings round behind the car. This is the "lag" you see when the car
    /// turns: lower is lazier and more cinematic, higher is tighter. 0 locks it rigidly behind.
    /// </summary>
    [Export] public float ChaseSpeed = 3.5f;

    /// <summary>Seconds after the player stops dragging before the view drifts back behind the car.</summary>
    [Export] public float RecentreDelay = 1.2f;

    /// <summary>How fast the player's look-around offset decays once recentring starts.</summary>
    [Export] public float RecentreSpeed = 1.5f;

    /// <summary>
    /// How quickly the car's heading is tracked for the chase reference. Too fast and the camera
    /// jitters on a slip angle; too slow and it lags through quick direction changes.
    /// </summary>
    [Export] public float HeadingSpeed = 8f;

    Vector3 _fixedPivot;
    Vector3 _pan;      // manual pan offset, world space
    Vector3 _centre;   // smoothed orbit centre
    bool _hasCentre;
    bool _rotating;
    bool _panning;

    float _chaseYaw;       // smoothed car heading, radians
    float _headOffset;     // player's look-around yaw, radians relative to the car heading
    bool _hasChase;
    float _sinceDrag;      // seconds since the last rotate-drag

    public override void _Ready()
    {
        _fixedPivot = Target != null ? Target.GlobalPosition : GlobalPosition;
        _centre = _fixedPivot;
        _hasCentre = true;
        Distance = Mathf.Clamp(Distance, MinDistance, MaxDistance);
        ApplyCentre(_centre);
    }

    public override void _PhysicsProcess(double delta)
    {
        // IsInstanceValid, not "!= null": a freed node keeps its C# reference, but its native
        // instance is gone, so reading Target.GlobalPosition would throw ObjectDisposedException.
        bool hasTarget = GodotObject.IsInstanceValid(Target);

        Vector3 wanted = (hasTarget && FollowTarget ? Target.GlobalPosition : _fixedPivot) + _pan;
        bool smooth = hasTarget && FollowTarget && FollowSpeed > 0f;

        if (!_hasCentre) _centre = wanted;
        else if (smooth) _centre = _centre.Lerp(wanted, 1f - MathF.Exp(-FollowSpeed * (float)delta));
        else _centre = wanted;
        _hasCentre = true;

        if (UseGamepad) ApplyStick(ReadStick(), (float)delta);
        UpdateChase((float)delta, hasTarget);
        ApplyCentre(_centre);
    }

    /// <summary>The right stick as (x, y) in -1..1 from the connected pad with the largest deflection.</summary>
    static Vector2 ReadStick()
    {
        Vector2 best = Vector2.Zero;
        foreach (int device in Input.GetConnectedJoypads())
        {
            var v = new Vector2(Input.GetJoyAxis(device, JoyAxis.RightX), Input.GetJoyAxis(device, JoyAxis.RightY));
            if (v.LengthSquared() > best.LengthSquared()) best = v;
        }
        return best;
    }

    /// <summary>
    /// Orbit from a stick deflection: right turns the view right, up looks up. Feeds the same state
    /// as the mouse drag, so in chase mode it moves the offset from the car's heading and the view
    /// recentres behind the car after RecentreDelay once the stick is released.
    /// </summary>
    public void ApplyStick(Vector2 stick, float dt)
    {
        float len = stick.Length();
        if (len <= StickDeadzone) return;

        float scaled = Mathf.Clamp((len - StickDeadzone) / MathF.Max(1f - StickDeadzone, 0.01f), 0f, 1f);
        Vector2 v = stick / len * MathF.Pow(scaled, MathF.Max(StickCurve, 0.1f));

        float yawStep = -v.X * StickYawSpeed * dt;                 // stick right = view turns right
        float pitchStep = v.Y * (InvertStickY ? -1f : 1f) * StickPitchSpeed * dt;

        if (ChaseMode)
        {
            _headOffset += Mathf.DegToRad(yawStep);
            _sinceDrag = 0f;
        }
        else
        {
            YawDeg = Mathf.Wrap(YawDeg + yawStep, 0f, 360f);
        }
        PitchDeg = Mathf.Clamp(PitchDeg + pitchStep, MinPitchDeg, MaxPitchDeg);
    }

    /// <summary>
    /// Work out what world yaw the camera should sit at. In chase mode that is the car's heading
    /// plus the player's look-around offset; the heading is low-passed so the camera swings behind
    /// the car with a lag instead of snapping to it, and the offset decays back to zero once the
    /// player stops dragging so the view settles straight behind after a look-around.
    /// </summary>
    void UpdateChase(float dt, bool hasTarget)
    {
        _sinceDrag += dt;

        if (!ChaseMode || !hasTarget)
        {
            _chaseYaw = YawDeg;
            return;
        }

        // The car's travel direction, not its facing: at speed the camera should sit behind where
        // the car is GOING. At a crawl that vector is noise, so fall back to the facing.
        Basis b = Target.GlobalTransform.Basis;
        Vector3 heading = -b.Z;
        Vector3 vel = (Target as RigidBody3D)?.LinearVelocity ?? Vector3.Zero;
        if (vel.LengthSquared() > 1f) heading = vel;
        heading.Y = 0f;
        if (heading.LengthSquared() < 1e-6f) return; // stationary, keep the last heading
        float targetYaw = Mathf.RadToDeg(MathF.Atan2(-heading.X, -heading.Z));

        if (!_hasChase) { _chaseYaw = targetYaw; _hasChase = true; }
        else
        {
            // LerpAngle, not Lerp: the heading wraps at 0/360, and a plain lerp would take the long
            // way round (and spin the camera) every time the car crosses it.
            float t = 1f - MathF.Exp(-ChaseSpeed * dt);
            _chaseYaw = Mathf.RadToDeg(Mathf.LerpAngle(Mathf.DegToRad(_chaseYaw),
                                                       Mathf.DegToRad(targetYaw), t));
        }

        // Decay the look-around offset back to straight-behind, but only after a pause, so a drag
        // holds while you are using it.
        if (_sinceDrag > RecentreDelay && RecentreSpeed > 0f)
            _headOffset = Mathf.Lerp(_headOffset, 0f, 1f - MathF.Exp(-RecentreSpeed * dt));

        YawDeg = Mathf.Wrap(_chaseYaw + Mathf.RadToDeg(_headOffset), 0f, 360f);
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseButton button:
                HandleButton(button);
                break;

            case InputEventMouseMotion motion when _rotating || _panning:
                // Drag down raises the camera (you end up looking down at the car). Flip this sign
                // if you prefer the opposite feel.
                if (_rotating)
                {
                    // In chase mode the drag drives the offset from the car's heading, not the world
                    // yaw; the heading keeps moving underneath it, so storing it in the world would
                    // make the view snap the moment the car turned. Both paths feed YawDeg, which
                    // UpdateChase then rebuilds from heading + offset.
                    if (ChaseMode)
                    {
                        _headOffset += Mathf.DegToRad(-motion.Relative.X * RotateSensitivity);
                        _sinceDrag = 0f;
                    }
                    else
                    {
                        YawDeg = Mathf.Wrap(YawDeg - motion.Relative.X * RotateSensitivity, 0f, 360f);
                    }

                    PitchDeg = Mathf.Clamp(PitchDeg + motion.Relative.Y * RotateSensitivity,
                        MinPitchDeg, MaxPitchDeg);
                }

                // Drag right moves the car right, drag down moves it down: pan the centre the
                // opposite way, scaled by distance so it feels the same zoomed in or out.
                if (_panning)
                {
                    Basis b = GlobalTransform.Basis;
                    _pan += (b.X * -motion.Relative.X + b.Y * motion.Relative.Y) * Distance * PanSensitivity;
                }

                GetViewport().SetInputAsHandled();
                break;
        }
    }

    void HandleButton(InputEventMouseButton button)
    {
        if (button.Pressed && button.ButtonIndex == MouseButton.WheelUp)
        {
            SetDistance(Distance * (1f - ZoomStep));
            GetViewport().SetInputAsHandled();
        }
        else if (button.Pressed && button.ButtonIndex == MouseButton.WheelDown)
        {
            SetDistance(Distance * (1f + ZoomStep));
            GetViewport().SetInputAsHandled();
        }
        else if (button.ButtonIndex == RotateButton)
        {
            _rotating = button.Pressed;
            GetViewport().SetInputAsHandled();
        }
        else if (button.ButtonIndex == PanButton)
        {
            _panning = button.Pressed;
            GetViewport().SetInputAsHandled();
        }
    }

    /// <summary>Zoom, clamped to the configured range.</summary>
    public void SetDistance(float distance) =>
        Distance = Mathf.Clamp(distance, MinDistance, MaxDistance);

    /// <summary>Drop any manual pan and re-centre on the target.</summary>
    public void ResetPan() => _pan = Vector3.Zero;

    void ApplyCentre(Vector3 centre)
    {
        float yaw = Mathf.DegToRad(YawDeg);
        float pitch = Mathf.DegToRad(PitchDeg);

        // Spherical offset: yaw around world Y, then elevation above the horizon. Godot's forward
        // is -Z, so placing the camera at centre + offset and looking at the centre is enough.
        Vector3 dir = new(0f, MathF.Sin(pitch), MathF.Cos(pitch));
        Vector3 offset = new Basis(Vector3.Up, yaw) * (dir * Distance);

        GlobalPosition = centre + offset;
        LookAt(centre, Vector3.Up);
    }
}
