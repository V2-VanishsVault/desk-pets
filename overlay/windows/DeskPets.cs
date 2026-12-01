// The floating desk pet for Windows: a small see-through window on top of
// every app, that follows the pointer from screen to screen and to whichever
// virtual desktop is in use. The Windows twin of ../DeskPets.swift.
//
// Written in C# 5 for the compiler and the .NET Framework that come with
// Windows 10 and 11 (build.ps1 compiles it), so nobody installs anything.
//
// The pet is drawn here, natively, from the pet's own pictures (what
// hooks/drawing.ts draws as SVG for the pane): the clips frame by frame, idle
// breathing, typing hands, and blue helpers for subagents. The plugin talks to
// it over HTTP on 127.0.0.1, on a port and with a token written to
// %USERPROFILE%\.claude\desk-pets\overlay.json; every request carries the
// token, and a request from a web page (one with an Origin) is refused.
//
//   POST /pet    {"key", "name", "still", "hands", "clips"}   a pet's pictures, once per pet
//   POST /state  {"session", "seq", "name", "line", "anim", "part", "pet", "helpers"}
//                answers 409 when it doesn't have that pet yet
//   POST /bye    {"session"}   the session ended
//   POST /quit                 close the floating pet
//   GET  /ping                 is it running?
//   GET  /snapshot             saves what the window shows as snapshot.png (for testing)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Shapes = System.Windows.Shapes;

namespace DeskPets
{
    static class Places
    {
        public static readonly string Folder = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "desk-pets");
        public static readonly string Info = System.IO.Path.Combine(Folder, "overlay.json");
        public static readonly string Stopped = System.IO.Path.Combine(Folder, "stopped");
        public static readonly string Settings = System.IO.Path.Combine(Folder, "overlay-settings.json");
        public static readonly string Snapshot = System.IO.Path.Combine(Folder, "snapshot.png");
    }

    static class Json
    {
        public static JavaScriptSerializer Make()
        {
            var serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = int.MaxValue;
            serializer.RecursionLimit = 64;
            return serializer;
        }

        public static Dictionary<string, object> Parse(byte[] body)
        {
            var parsed = Make().DeserializeObject(Encoding.UTF8.GetString(body)) as Dictionary<string, object>;
            if (parsed == null) throw new FormatException("not a JSON object");
            return parsed;
        }

        public static string Text(Dictionary<string, object> map, string key)
        {
            object value;
            return map.TryGetValue(key, out value) && value != null ? value.ToString() : "";
        }

        public static double Number(Dictionary<string, object> map, string key)
        {
            object value;
            return map.TryGetValue(key, out value) && value != null ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : 0;
        }

        public static IEnumerable<object> List(Dictionary<string, object> map, string key)
        {
            object value;
            if (!map.TryGetValue(key, out value) || value == null) return new object[0];
            var list = value as System.Collections.IEnumerable;
            return list == null || value is string ? new object[0] : list.Cast<object>();
        }

        public static Dictionary<string, object> Map(Dictionary<string, object> map, string key)
        {
            object value;
            return map.TryGetValue(key, out value) ? value as Dictionary<string, object> : null;
        }
    }

    // ---------------------------------------------------------------- Pets

    class Hand
    {
        public double Cx, Cy, Rx, Ry;
    }

    class Piece
    {
        public List<BitmapSource> Frames = new List<BitmapSource>();
        public Rect Box;
    }

    class Pet
    {
        public string Key, Name;
        public BitmapSource Still, Tinted;
        public List<Hand> Hands = new List<Hand>();
        public Dictionary<string, List<Piece>> Clips = new Dictionary<string, List<Piece>>();

        // The pieces `anim` plays, or none for the still (pets.ts clipOf).
        public List<Piece> ClipOf(string anim)
        {
            List<Piece> pieces;
            if (anim == "idle") return new List<Piece>();
            if (anim == "typing")
                return Hands.Count == 0 && Clips.TryGetValue("working", out pieces) ? pieces : new List<Piece>();
            return Clips.TryGetValue(anim, out pieces) ? pieces : new List<Piece>();
        }

        // Reads a pet as the plugin sends it. Throws NotSupportedException when Windows can't read WebP.
        public static Pet From(Dictionary<string, object> map)
        {
            var pet = new Pet();
            pet.Key = Json.Text(map, "key");
            pet.Name = Json.Text(map, "name");
            pet.Still = Decode(Json.Text(map, "still"));
            pet.Tinted = Tint(pet.Still);
            foreach (var item in Json.List(map, "hands"))
            {
                var hand = item as Dictionary<string, object>;
                if (hand == null) continue;
                pet.Hands.Add(new Hand
                {
                    Cx = Json.Number(hand, "cx"), Cy = Json.Number(hand, "cy"),
                    Rx = Json.Number(hand, "rx"), Ry = Json.Number(hand, "ry")
                });
            }
            var clips = Json.Map(map, "clips") ?? new Dictionary<string, object>();
            foreach (var clip in clips)
            {
                var pieces = new List<Piece>();
                foreach (var item in (clip.Value as System.Collections.IEnumerable ?? new object[0]))
                {
                    var raw = item as Dictionary<string, object>;
                    if (raw == null) continue;
                    var box = Json.Map(raw, "box") ?? new Dictionary<string, object>();
                    var frames = Math.Max(1, (int)Json.Number(raw, "frames"));
                    var strip = Decode(Json.Text(raw, "webp"));
                    var piece = new Piece
                    {
                        Box = new Rect(Json.Number(box, "x"), Json.Number(box, "y"), Json.Number(box, "w"), Json.Number(box, "h"))
                    };
                    var frameWidth = strip.PixelWidth / frames;
                    for (var index = 0; index < frames && frameWidth > 0; index++)
                    {
                        var frame = new CroppedBitmap(strip, new Int32Rect(index * frameWidth, 0, frameWidth, strip.PixelHeight));
                        frame.Freeze();
                        piece.Frames.Add(frame);
                    }
                    if (piece.Frames.Count > 0) pieces.Add(piece);
                }
                if (pieces.Count > 0) pet.Clips[clip.Key] = pieces;
            }
            return pet;
        }

        static BitmapSource Decode(string base64)
        {
            using (var stream = new MemoryStream(Convert.FromBase64String(base64)))
            {
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var converted = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
                var bitmap = new WriteableBitmap(converted);
                bitmap.Freeze();
                return bitmap;
            }
        }

        static byte Clamp(double value)
        {
            return (byte)Math.Max(0, Math.Min(255, Math.Round(value)));
        }

        // A helper is the pet tinted shadow blue and a little see-through (drawing.ts CLONE_DEFS).
        static BitmapSource Tint(BitmapSource still)
        {
            int width = still.PixelWidth, height = still.PixelHeight, stride = width * 4;
            var pixels = new byte[height * stride];
            still.CopyPixels(pixels, stride, 0);
            for (var i = 0; i < pixels.Length; i += 4)
            {
                double b = pixels[i], g = pixels[i + 1], r = pixels[i + 2], a = pixels[i + 3];
                pixels[i] = Clamp(0.25 * r + 0.35 * g + 0.75 * b + 0.25 * 255);
                pixels[i + 1] = Clamp(0.30 * r + 0.35 * g + 0.15 * b + 0.08 * 255);
                pixels[i + 2] = Clamp(0.35 * r + 0.15 * g + 0.10 * b + 0.02 * 255);
                pixels[i + 3] = Clamp(a * 0.82);
            }
            var tinted = BitmapSource.Create(width, height, still.DpiX, still.DpiY, PixelFormats.Bgra32, null, pixels, stride);
            tinted.Freeze();
            return tinted;
        }
    }

    // One pet, drawn on the pane's 192 x 232 canvas: a clip frame by frame, or
    // the still, breathing when idle and with bouncing hands when typing.
    class PetView : Canvas
    {
        public const double Width0 = 192, Height0 = 232, FrameWidth = 192, FrameHeight = 208, StillTop = 24;
        const double HandsMiddle = FrameWidth / 2;

        string shown = "";
        Piece piece;
        bool isLooping;
        int frame;
        Image clipImage;

        public PetView()
        {
            Width = Width0;
            Height = Height0;
            ClipToBounds = false;
        }

        static bool IsCalm
        {
            get { return !SystemParameters.ClientAreaAnimation; }
        }

        // Draws `anim` (its piece `part`), unless that's what is drawn already.
        public void Show(Pet pet, string anim, int part, bool isHelper)
        {
            var key = pet.Key + "|" + anim + "|" + part + "|" + isHelper;
            if (key == shown) return;
            shown = key;
            Children.Clear();
            piece = null;
            clipImage = null;

            var pieces = isHelper ? new List<Piece>() : pet.ClipOf(anim);
            if (pieces.Count > 0)
            {
                piece = pieces[((part % pieces.Count) + pieces.Count) % pieces.Count];
                isLooping = pieces.Count == 1;
                frame = 0;
                clipImage = new Image { Width = piece.Box.Width, Height = piece.Box.Height, Stretch = Stretch.Fill, Source = piece.Frames[0] };
                SetLeft(clipImage, piece.Box.X);
                SetTop(clipImage, piece.Box.Y);
                Children.Add(clipImage);
                return;
            }

            var still = isHelper ? pet.Tinted : pet.Still;
            var who = new Canvas { Width = FrameWidth, Height = FrameHeight };
            SetTop(who, StillTop);
            var isTyping = anim == "typing" && pet.Hands.Count > 0;
            var body = StillImage(still);
            who.Children.Add(body);
            if (isTyping)
            {
                for (var index = 0; index < pet.Hands.Count; index++) who.Children.Add(HandTaps(still, pet.Hands[index], index));
                who.Children.Add(SpeedLines(pet.Hands));
            }
            else if (!IsCalm)
            {
                Breathe(body);
            }
            Children.Add(who);
            if (isHelper && !IsCalm)
            {
                who.Opacity = 0;
                who.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(0.45)));
            }
        }

        // Clip frames play at 10 a second (pets.ts CLIP_FPS); called that often.
        public void Tick()
        {
            if (piece == null || clipImage == null || IsCalm) return;
            var count = piece.Frames.Count;
            frame = isLooping ? (frame + 1) % count : Math.Min(frame + 1, count - 1);
            clipImage.Source = piece.Frames[frame];
        }

        static Image StillImage(BitmapSource still)
        {
            return new Image { Width = FrameWidth, Height = FrameHeight, Stretch = Stretch.Fill, Source = still };
        }

        static void Breathe(Image body)
        {
            var scale = new ScaleTransform(1, 1);
            body.RenderTransformOrigin = new Point(0.5, 1);
            body.RenderTransform = scale;
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            var x = new DoubleAnimation(1, 1.012, TimeSpan.FromSeconds(1.7)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease };
            var y = new DoubleAnimation(1, 0.988, TimeSpan.FromSeconds(1.7)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, x);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, y);
        }

        // A soft patch around a hand bouncing up and down, the hands taking turns (drawing.ts handTaps).
        static UIElement HandTaps(BitmapSource still, Hand hand, int index)
        {
            var patch = new Canvas { Width = FrameWidth, Height = FrameHeight };
            var mask = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                Center = new Point(hand.Cx, hand.Cy),
                GradientOrigin = new Point(hand.Cx, hand.Cy),
                RadiusX = hand.Rx,
                RadiusY = hand.Ry
            };
            mask.GradientStops.Add(new GradientStop(Colors.White, 0.5));
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1));
            patch.OpacityMask = mask;
            patch.Effect = new BlurEffect { Radius = 2 };
            var isSecond = index % 2 == 1;
            // drawing.ts starts these 0.13, 0.05 and 0.18 s into the tap; a start a
            // whole tap (0.26 s) later is the same, and never negative.
            patch.Children.Add(Tapping(still, isSecond ? 0.13 : 0, 1));
            patch.Children.Add(Tapping(still, isSecond ? 0.08 : 0.21, 0.55));
            return patch;
        }

        static Image Tapping(BitmapSource still, double startSeconds, double opacity)
        {
            var image = StillImage(still);
            image.Opacity = opacity;
            var move = new TranslateTransform(0, 0);
            image.RenderTransform = move;
            if (IsCalm) return image;
            var tap = new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromSeconds(0.26),
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = TimeSpan.FromSeconds(startSeconds)
            };
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            tap.KeyFrames.Add(new EasingDoubleKeyFrame(-5, KeyTime.FromTimeSpan(TimeSpan.Zero), ease));
            tap.KeyFrames.Add(new EasingDoubleKeyFrame(4, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.13)), ease));
            tap.KeyFrames.Add(new EasingDoubleKeyFrame(-5, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.26)), ease));
            move.BeginAnimation(TranslateTransform.YProperty, tap);
            return image;
        }

        // Three flickering strokes beside each hand (drawing.ts speedLines).
        static UIElement SpeedLines(List<Hand> hands)
        {
            var data = new StringBuilder();
            foreach (var hand in hands)
            {
                var side = hand.Cx < HandsMiddle ? -1 : 1;
                var x = hand.Cx + side * 22;
                var end = side * 7;
                data.AppendFormat(CultureInfo.InvariantCulture,
                    "M{0},{1} l{2},{3} M{4},{5} h{6} M{0},{7} l{2},{8} ",
                    x, hand.Cy - 13, end, -3, x + side * 2, hand.Cy - 3, end + side, hand.Cy + 7, 3);
            }
            var lines = new Shapes.Path
            {
                Data = Geometry.Parse(data.ToString()),
                Stroke = new SolidColorBrush(Color.FromRgb(0x7f, 0x97, 0xbd)),
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            if (!IsCalm)
            {
                var flick = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(0.18), RepeatBehavior = RepeatBehavior.Forever };
                flick.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                flick.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.09))));
                lines.BeginAnimation(OpacityProperty, flick);
            }
            return lines;
        }
    }

    // ---------------------------------------------------------------- Win32

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        public const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
        public const int SW_RESTORE = 9;
        public const byte VK_MENU = 0x12;
        public const uint KEYEVENTF_KEYUP = 0x2;

        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT point);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out RECT rect);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr window, int index, int value);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    }

    // Windows' own, documented way to tell and change which virtual desktop a window is on.
    [ComImport, Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr window, out int isOnCurrent);
        [PreserveSig] int GetWindowDesktopId(IntPtr window, out Guid desktop);
        [PreserveSig] int MoveWindowToDesktop(IntPtr window, ref Guid desktop);
    }

    [ComImport, Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a")]
    class VirtualDesktopManager
    {
    }

    // ---------------------------------------------------------------- Settings

    class Settings
    {
        public double Scale { get; set; }
        public bool Follows { get; set; }
        // Where the pet sits on each screen: pixels from the right and bottom of its work area.
        public Dictionary<string, double[]> Spots { get; set; }

        public Settings()
        {
            Scale = 0.8;
            Follows = true;
            Spots = new Dictionary<string, double[]>();
        }

        public static Settings Load()
        {
            try
            {
                var loaded = Json.Make().Deserialize<Settings>(File.ReadAllText(Places.Settings));
                if (loaded != null && loaded.Spots != null) return loaded;
            }
            catch (Exception)
            {
            }
            return new Settings();
        }

        public void Save()
        {
            try
            {
                File.WriteAllText(Places.Settings, Json.Make().Serialize(this));
            }
            catch (Exception)
            {
            }
        }
    }

    // ---------------------------------------------------------------- The window

    class PetWindow : Window
    {
        const double BaseWidth = 320, BubbleRoom = 64, HelperRoom = 112, HelperShrink = 0.4, FollowDelay = 0.8;
        const int MaxHelpers = 4;
        const string ClaudeProcess = "Claude";

        readonly Controller controller;
        readonly Settings settings = Settings.Load();
        readonly StackPanel helpers = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom };
        readonly Border bubble = new Border();
        readonly TextBlock bubbleText = new TextBlock();
        readonly PetView pet = new PetView();
        readonly Border petHost = new Border();
        readonly TranslateTransform hop = new TranslateTransform();
        readonly List<PetView> helperViews = new List<PetView>();
        IVirtualDesktopManager desktops;
        IntPtr handle;
        string screenName;
        string candidate;
        DateTime candidateSince;
        bool isDragging, hasMoved;
        Native.POINT dragMouse;
        Native.RECT dragRect;
        int ticks;
        string helpersShown = "";

        public PetWindow(Controller controller)
        {
            this.controller = controller;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            Title = "Desk pet";
            // Off screen until it's placed, so it never flashes in a corner.
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -10000;
            Top = -10000;

            bubbleText.FontFamily = new FontFamily("Segoe UI");
            bubbleText.FontWeight = FontWeights.SemiBold;
            bubbleText.FontSize = 12;
            bubbleText.Foreground = new SolidColorBrush(Color.FromRgb(0x1d, 0x22, 0x30));
            bubbleText.TextWrapping = TextWrapping.Wrap;
            bubbleText.TextAlignment = TextAlignment.Center;
            bubbleText.TextTrimming = TextTrimming.CharacterEllipsis;
            bubbleText.MaxHeight = 34;
            bubble.Child = bubbleText;
            bubble.Background = new SolidColorBrush(Color.FromArgb(0xf5, 0xff, 0xff, 0xff));
            bubble.CornerRadius = new CornerRadius(12);
            bubble.Padding = new Thickness(11, 5, 11, 5);
            bubble.HorizontalAlignment = HorizontalAlignment.Center;
            bubble.Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Direction = 270, Opacity = 0.28 };
            bubble.Opacity = 0;
            Panel.SetZIndex(bubble, 1);

            petHost.Child = pet;
            petHost.HorizontalAlignment = HorizontalAlignment.Center;
            petHost.RenderTransform = hop;
            petHost.Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 3, Direction = 270, Opacity = 0.35 };

            var column = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center };
            column.Children.Add(helpers);
            column.Children.Add(bubble);
            column.Children.Add(petHost);
            var root = new Grid();
            root.Children.Add(column);
            Content = root;
            ApplyScale();

            // Only the pet, its bubble and its helpers are drawn, so clicks
            // anywhere else in the window fall through to the app beneath.
            foreach (var grabbable in new FrameworkElement[] { petHost, bubble, helpers })
            {
                grabbable.MouseLeftButtonDown += Grab;
                grabbable.MouseMove += Drag;
                grabbable.MouseLeftButtonUp += Release;
                grabbable.MouseRightButtonUp += ShowMenu;
            }

            SourceInitialized += delegate
            {
                handle = new WindowInteropHelper(this).Handle;
                var style = Native.GetWindowLong(handle, Native.GWL_EXSTYLE);
                Native.SetWindowLong(handle, Native.GWL_EXSTYLE, style | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
                try
                {
                    desktops = (IVirtualDesktopManager)new VirtualDesktopManager();
                }
                catch (Exception)
                {
                    desktops = null;
                }
            };
            DpiChanged += delegate { Dispatcher.BeginInvoke(new Action(PlaceOnCurrent), DispatcherPriority.Background); };
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += delegate { Dispatcher.BeginInvoke(new Action(PlaceOnCurrent)); };

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += delegate { Tick(); };
            timer.Start();
        }

        public string PetName = "Desk pet";

        void ApplyScale()
        {
            var scale = settings.Scale;
            Width = Math.Ceiling(BaseWidth * scale);
            Height = Math.Ceiling(BubbleRoom + (PetView.Height0 + HelperRoom) * scale);
            pet.LayoutTransform = new ScaleTransform(scale, scale);
            bubble.MaxWidth = Width - 24;
            bubble.Margin = new Thickness(0, 4, 0, -14 * scale);
        }

        public void Draw(Pet shownPet, string anim, int part, string line, List<string> tasks)
        {
            PetName = shownPet.Name;
            pet.Show(shownPet, anim, part, false);
            bubbleText.Text = line;
            var wanted = string.IsNullOrEmpty(line) ? 0.0 : 1.0;
            if (bubble.Opacity != wanted)
                bubble.BeginAnimation(OpacityProperty, new DoubleAnimation(wanted, TimeSpan.FromSeconds(0.25)));
            DrawHelpers(shownPet, tasks);
            if (!IsVisible)
            {
                Show();
                PlaceOn(ScreenUnderPointer());
            }
        }

        void DrawHelpers(Pet shownPet, List<string> tasks)
        {
            var key = shownPet.Key + "|" + string.Join("\n", tasks) + "|" + settings.Scale;
            if (key == helpersShown) return;
            helpersShown = key;
            helpers.Children.Clear();
            helperViews.Clear();
            var size = settings.Scale * HelperShrink;
            foreach (var task in tasks.Take(MaxHelpers))
            {
                var view = new PetView { LayoutTransform = new ScaleTransform(size, size) };
                view.Show(shownPet, "typing", 0, true);
                helperViews.Add(view);
                var label = new TextBlock
                {
                    Text = task,
                    FontFamily = new FontFamily("Segoe UI"),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 10,
                    Foreground = Brushes.White,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = PetView.Width0 * size,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Effect = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 1, Direction = 270, Opacity = 1, Color = Colors.Black }
                };
                var box = new StackPanel { Margin = new Thickness(1, 0, 1, 0) };
                box.Children.Add(view);
                box.Children.Add(label);
                helpers.Children.Add(box);
            }
            if (tasks.Count > MaxHelpers)
            {
                helpers.Children.Add(new TextBlock
                {
                    Text = "+" + (tasks.Count - MaxHelpers),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    Effect = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 1, Opacity = 1, Color = Colors.Black }
                });
            }
        }

        // ---- Where it sits

        static Forms.Screen ScreenUnderPointer()
        {
            Native.POINT point;
            Native.GetCursorPos(out point);
            return Forms.Screen.FromPoint(new System.Drawing.Point(point.X, point.Y));
        }

        void PlaceOnCurrent()
        {
            var current = Forms.Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName == screenName);
            PlaceOn(current ?? ScreenUnderPointer());
        }

        // Puts the pet in its spot on `screen`: where it was last left there, else the bottom right.
        void PlaceOn(Forms.Screen screen)
        {
            if (handle == IntPtr.Zero || screen == null) return;
            Native.RECT rect;
            Native.GetWindowRect(handle, out rect);
            int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
            var area = screen.WorkingArea;
            double[] spot;
            if (!settings.Spots.TryGetValue(screen.DeviceName, out spot) || spot == null || spot.Length != 2) spot = new double[] { 16, 0 };
            var x = (int)Math.Min(Math.Max(area.Right - spot[0] - width, area.Left), area.Right - width);
            var y = (int)Math.Min(Math.Max(area.Bottom - spot[1] - height, area.Top), area.Bottom - height);
            Native.SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            screenName = screen.DeviceName;
        }

        // Fades out and back in on the screen the pointer moved to.
        void HopTo(Forms.Screen screen)
        {
            screenName = screen.DeviceName;
            var fade = new DoubleAnimation(0, TimeSpan.FromSeconds(0.15));
            fade.Completed += delegate
            {
                PlaceOn(screen);
                BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromSeconds(0.2)));
            };
            BeginAnimation(OpacityProperty, fade);
        }

        void Tick()
        {
            pet.Tick();
            if (!IsVisible || handle == IntPtr.Zero) return;
            ticks++;

            // Follow the pointer to another screen once it has stayed there a moment.
            var screen = ScreenUnderPointer();
            if (!settings.Follows || isDragging || screen == null || screen.DeviceName == screenName)
            {
                candidate = null;
            }
            else if (candidate == screen.DeviceName)
            {
                if ((DateTime.Now - candidateSince).TotalSeconds >= FollowDelay)
                {
                    candidate = null;
                    HopTo(screen);
                }
            }
            else
            {
                candidate = screen.DeviceName;
                candidateSince = DateTime.Now;
            }

            // Come along to whichever virtual desktop is in use, twice a second.
            if (desktops != null && ticks % 5 == 0) FollowDesktop();
        }

        void FollowDesktop()
        {
            try
            {
                int isOnCurrent;
                if (desktops.IsWindowOnCurrentVirtualDesktop(handle, out isOnCurrent) != 0 || isOnCurrent != 0) return;
                var front = Native.GetForegroundWindow();
                Guid desktop;
                if (front == IntPtr.Zero || desktops.GetWindowDesktopId(front, out desktop) != 0 || desktop == Guid.Empty) return;
                desktops.MoveWindowToDesktop(handle, ref desktop);
            }
            catch (Exception)
            {
                desktops = null;
            }
        }

        // ---- Mouse

        void Grab(object sender, MouseButtonEventArgs e)
        {
            Native.GetCursorPos(out dragMouse);
            Native.GetWindowRect(handle, out dragRect);
            isDragging = true;
            hasMoved = false;
            ((UIElement)sender).CaptureMouse();
            e.Handled = true;
        }

        void Drag(object sender, MouseEventArgs e)
        {
            if (!isDragging) return;
            Native.POINT now;
            Native.GetCursorPos(out now);
            int dx = now.X - dragMouse.X, dy = now.Y - dragMouse.Y;
            if (Math.Abs(dx) + Math.Abs(dy) > 4) hasMoved = true;
            if (hasMoved)
                Native.SetWindowPos(handle, IntPtr.Zero, dragRect.Left + dx, dragRect.Top + dy, 0, 0,
                    Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }

        void Release(object sender, MouseButtonEventArgs e)
        {
            if (!isDragging) return;
            isDragging = false;
            ((UIElement)sender).ReleaseMouseCapture();
            e.Handled = true;
            if (!hasMoved)
            {
                Boop();
                BringClaudeForward();
                return;
            }
            Native.RECT rect;
            Native.GetWindowRect(handle, out rect);
            var screen = Forms.Screen.FromPoint(new System.Drawing.Point((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2));
            var area = screen.WorkingArea;
            settings.Spots[screen.DeviceName] = new double[] { Math.Max(area.Right - rect.Right, 0), Math.Max(area.Bottom - rect.Bottom, 0) };
            settings.Save();
            PlaceOn(screen);
        }

        // A little hop when clicked.
        void Boop()
        {
            if (!SystemParameters.ClientAreaAnimation) return;
            var jump = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(0.35) };
            jump.KeyFrames.Add(new EasingDoubleKeyFrame(-12, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.14)), new QuadraticEase()));
            jump.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.35)), new QuadraticEase()));
            hop.BeginAnimation(TranslateTransform.YProperty, jump);
        }

        static void BringClaudeForward()
        {
            var claude = Process.GetProcessesByName(ClaudeProcess).FirstOrDefault(process => process.MainWindowHandle != IntPtr.Zero);
            if (claude == null) return;
            var window = claude.MainWindowHandle;
            if (Native.IsIconic(window)) Native.ShowWindow(window, Native.SW_RESTORE);
            // Windows lets a window come forward after a key press; a tap of Alt is the usual way.
            Native.keybd_event(Native.VK_MENU, 0, 0, UIntPtr.Zero);
            Native.keybd_event(Native.VK_MENU, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
            Native.SetForegroundWindow(window);
        }

        void ShowMenu(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            var menu = new ContextMenu();
            menu.Items.Add(new MenuItem { Header = PetName, IsEnabled = false });
            menu.Items.Add(new Separator());

            var follow = new MenuItem { Header = "Follow the pointer between screens", IsCheckable = true, IsChecked = settings.Follows };
            follow.Click += delegate
            {
                settings.Follows = !settings.Follows;
                settings.Save();
            };
            menu.Items.Add(follow);

            var size = new MenuItem { Header = "Size" };
            foreach (var choice in new[] { Tuple.Create("Small", 0.6), Tuple.Create("Medium", 0.8), Tuple.Create("Large", 1.0) })
            {
                var value = choice.Item2;
                var item = new MenuItem { Header = choice.Item1, IsCheckable = true, IsChecked = Math.Abs(settings.Scale - value) < 0.01 };
                item.Click += delegate
                {
                    settings.Scale = value;
                    settings.Save();
                    helpersShown = "";
                    ApplyScale();
                    controller.Redraw();
                    Dispatcher.BeginInvoke(new Action(PlaceOnCurrent), DispatcherPriority.Background);
                };
                size.Items.Add(item);
            }
            menu.Items.Add(size);

            var corner = new MenuItem { Header = "Back to the corner" };
            corner.Click += delegate
            {
                if (screenName != null) settings.Spots.Remove(screenName);
                settings.Save();
                PlaceOnCurrent();
            };
            menu.Items.Add(corner);
            menu.Items.Add(new Separator());

            var quit = new MenuItem { Header = "Put the pet back in Claude" };
            quit.Click += delegate
            {
                try
                {
                    File.WriteAllText(Places.Stopped, "1");
                }
                catch (Exception)
                {
                }
                Application.Current.Shutdown();
            };
            menu.Items.Add(quit);

            menu.PlacementTarget = (UIElement)sender;
            menu.IsOpen = true;
        }

        // What the window shows, as a PNG beside overlay.json.
        public string Snapshot()
        {
            var content = (FrameworkElement)Content;
            var picture = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            picture.Render(content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(picture));
            using (var file = File.Create(Places.Snapshot)) encoder.Save(file);
            Native.RECT rect;
            Native.GetWindowRect(handle, out rect);
            return Places.Snapshot + "\n" + rect.Left + "," + rect.Top + " " + (rect.Right - rect.Left) + "x" + (rect.Bottom - rect.Top) + "\nvisible=" + IsVisible;
        }
    }

    // ---------------------------------------------------------------- State

    class SessionState
    {
        public double Seq;
        public DateTime At;
        public string Name, Line, Anim, PetKey;
        public int Part;
        public List<string> Helpers;
    }

    class Controller
    {
        readonly Dictionary<string, Pet> pets = new Dictionary<string, Pet>();
        readonly Dictionary<string, SessionState> sessions = new Dictionary<string, SessionState>();
        SessionState last;
        PetWindow window;

        public void Start()
        {
            window = new PetWindow(this);
        }

        // On the UI thread. False when the pet isn't known yet (the plugin then sends it).
        public bool Receive(Dictionary<string, object> map)
        {
            var state = new SessionState
            {
                Seq = Json.Number(map, "seq"),
                At = DateTime.Now,
                Name = Json.Text(map, "name"),
                Line = Json.Text(map, "line"),
                Anim = Json.Text(map, "anim"),
                Part = (int)Json.Number(map, "part"),
                PetKey = Json.Text(map, "pet"),
                Helpers = Json.List(map, "helpers").Select(task => task == null ? "" : task.ToString()).ToList()
            };
            if (!pets.ContainsKey(state.PetKey)) return false;
            var session = Json.Text(map, "session");
            SessionState known;
            // Sends can overtake each other; a stale one changes nothing.
            if (sessions.TryGetValue(session, out known) && known.Seq >= state.Seq) return true;
            sessions[session] = state;
            Redraw();
            return true;
        }

        public void AddPet(Pet pet)
        {
            pets[pet.Key] = pet;
        }

        public void Forget(string session)
        {
            sessions.Remove(session);
            Redraw();
        }

        // Draws the session that changed last, or the last pet shown, resting, once none is left.
        public void Redraw()
        {
            var latest = sessions.Values.OrderByDescending(state => state.At).FirstOrDefault();
            Pet pet;
            if (latest != null && pets.TryGetValue(latest.PetKey, out pet))
            {
                last = latest;
                window.Draw(pet, latest.Anim, latest.Part, latest.Line, latest.Helpers);
            }
            else if (last != null && pets.TryGetValue(last.PetKey, out pet))
            {
                window.Draw(pet, "idle", 0, "", new List<string>());
            }
        }

        public string Snapshot()
        {
            return window.Snapshot();
        }
    }

    // ---------------------------------------------------------------- A tiny HTTP server

    class Server
    {
        const int MaxHeader = 64 * 1024, MaxBody = 32 * 1024 * 1024;
        readonly Controller controller;
        readonly Dispatcher ui;
        readonly string token;
        TcpListener listener;

        public Server(Controller controller, Dispatcher ui)
        {
            this.controller = controller;
            this.ui = ui;
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            token = string.Concat(bytes.Select(b => b.ToString("x2")));
        }

        public void Start()
        {
            Directory.CreateDirectory(Places.Folder);
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            File.WriteAllText(Places.Info, "{\"port\":" + port + ",\"token\":\"" + token + "\"}");
            var thread = new Thread(Accept) { IsBackground = true, Name = "desk-pets server" };
            thread.Start();
        }

        public void Stop()
        {
            try
            {
                listener.Stop();
                File.Delete(Places.Info);
            }
            catch (Exception)
            {
            }
        }

        void Accept()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch (Exception)
                {
                    return;
                }
                ThreadPool.QueueUserWorkItem(delegate { Serve(client); });
            }
        }

        static int Find(List<byte> data, byte[] needle, int from)
        {
            for (var i = Math.Max(from, 0); i <= data.Count - needle.Length; i++)
            {
                var found = true;
                for (var j = 0; j < needle.Length && found; j++) found = data[i + j] == needle[j];
                if (found) return i;
            }
            return -1;
        }

        void Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 3000;
                    var stream = client.GetStream();
                    var buffer = new List<byte>();
                    var chunk = new byte[64 * 1024];
                    var blank = Encoding.ASCII.GetBytes("\r\n\r\n");
                    var headerEnd = -1;
                    while (headerEnd < 0)
                    {
                        if (buffer.Count > MaxHeader) return;
                        var count = stream.Read(chunk, 0, chunk.Length);
                        if (count <= 0) return;
                        buffer.AddRange(chunk.Take(count));
                        headerEnd = Find(buffer, blank, buffer.Count - count - blank.Length);
                    }
                    var lines = Encoding.ASCII.GetString(buffer.GetRange(0, headerEnd).ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
                    var request = lines[0].Split(' ');
                    if (request.Length < 2)
                    {
                        Reply(stream, 400, "bad request");
                        return;
                    }
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var line in lines.Skip(1))
                    {
                        var colon = line.IndexOf(':');
                        if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                    }

                    // Only the plugin, which can read overlay.json, may talk to the pet; never a web page.
                    string given;
                    if (headers.ContainsKey("Origin") || !headers.TryGetValue("X-Desk-Pets-Token", out given) || !SameText(given, token))
                    {
                        Reply(stream, 403, "forbidden");
                        return;
                    }

                    var body = buffer.Skip(headerEnd + blank.Length).ToList();
                    string encoding;
                    if (headers.TryGetValue("Transfer-Encoding", out encoding) && encoding.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var ending = Encoding.ASCII.GetBytes("0\r\n\r\n");
                        while (!EndsWith(body, ending))
                        {
                            if (body.Count > MaxBody) return;
                            var count = stream.Read(chunk, 0, chunk.Length);
                            if (count <= 0) return;
                            body.AddRange(chunk.Take(count));
                        }
                        body = Dechunk(body);
                        if (body == null)
                        {
                            Reply(stream, 400, "bad chunks");
                            return;
                        }
                    }
                    else
                    {
                        string lengthText;
                        int length = 0;
                        if (headers.TryGetValue("Content-Length", out lengthText)) int.TryParse(lengthText, out length);
                        if (length > MaxBody)
                        {
                            Reply(stream, 413, "too large");
                            return;
                        }
                        while (body.Count < length)
                        {
                            var count = stream.Read(chunk, 0, chunk.Length);
                            if (count <= 0) return;
                            body.AddRange(chunk.Take(count));
                        }
                        if (body.Count > length) body = body.GetRange(0, length);
                    }

                    var answer = Handle(request[0], request[1], body.ToArray());
                    Reply(stream, answer.Item1, answer.Item2);
                }
                catch (Exception)
                {
                }
            }
        }

        static bool SameText(string a, string b)
        {
            if (a.Length != b.Length) return false;
            var difference = 0;
            for (var i = 0; i < a.Length; i++) difference |= a[i] ^ b[i];
            return difference == 0;
        }

        static bool EndsWith(List<byte> data, byte[] ending)
        {
            if (data.Count < ending.Length) return false;
            for (var i = 0; i < ending.Length; i++)
                if (data[data.Count - ending.Length + i] != ending[i]) return false;
            return true;
        }

        static List<byte> Dechunk(List<byte> data)
        {
            var output = new List<byte>();
            var index = 0;
            var crlf = Encoding.ASCII.GetBytes("\r\n");
            while (true)
            {
                var lineEnd = Find(data, crlf, index);
                if (lineEnd < 0) return null;
                var sizeText = Encoding.ASCII.GetString(data.GetRange(index, lineEnd - index).ToArray()).Split(';')[0].Trim();
                int size;
                if (!int.TryParse(sizeText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out size)) return null;
                if (size == 0) return output;
                var start = lineEnd + 2;
                if (start + size + 2 > data.Count) return null;
                output.AddRange(data.GetRange(start, size));
                index = start + size + 2;
            }
        }

        Tuple<int, string> Handle(string method, string path, byte[] body)
        {
            if (method == "GET" && path == "/ping") return Tuple.Create(200, "ok");
            if (method == "GET" && path == "/snapshot")
                return Tuple.Create(200, (string)ui.Invoke(new Func<string>(controller.Snapshot)));
            if (method == "POST" && path == "/quit")
            {
                ui.BeginInvoke(new Action(() => Application.Current.Shutdown()));
                return Tuple.Create(204, "");
            }
            if (method != "POST") return Tuple.Create(404, "not found");

            Dictionary<string, object> map;
            try
            {
                map = Json.Parse(body);
            }
            catch (Exception)
            {
                return Tuple.Create(400, "bad JSON");
            }
            if (path == "/pet")
            {
                Pet pet;
                try
                {
                    pet = Pet.From(map);
                }
                catch (NotSupportedException)
                {
                    return Tuple.Create(415, "Windows can't read WebP pictures here. Install Webp Image Extensions from the Microsoft Store.");
                }
                catch (Exception error)
                {
                    return Tuple.Create(400, "bad pet: " + error.Message);
                }
                ui.Invoke(new Action(() => controller.AddPet(pet)));
                return Tuple.Create(204, "");
            }
            if (path == "/state")
            {
                var known = (bool)ui.Invoke(new Func<bool>(() => controller.Receive(map)));
                return known ? Tuple.Create(204, "") : Tuple.Create(409, "send the pet first");
            }
            if (path == "/bye")
            {
                var session = Json.Text(map, "session");
                ui.BeginInvoke(new Action(() => controller.Forget(session)));
                return Tuple.Create(204, "");
            }
            return Tuple.Create(404, "not found");
        }

        static void Reply(NetworkStream stream, int status, string text)
        {
            var reasons = new Dictionary<int, string>
            {
                { 200, "OK" }, { 204, "No Content" }, { 400, "Bad Request" }, { 403, "Forbidden" },
                { 404, "Not Found" }, { 409, "Conflict" }, { 413, "Payload Too Large" }, { 415, "Unsupported Media Type" }
            };
            string reason;
            if (!reasons.TryGetValue(status, out reason)) reason = "Error";
            var body = Encoding.UTF8.GetBytes(text);
            var head = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: "
                + body.Length + "\r\nConnection: close\r\n\r\n");
            stream.Write(head, 0, head.Length);
            stream.Write(body, 0, body.Length);
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool isFirst;
            using (var only = new Mutex(true, "Local\\DeskPetsOverlay", out isFirst))
            {
                // Already floating.
                if (!isFirst) return;
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var controller = new Controller();
                controller.Start();
                var server = new Server(controller, app.Dispatcher);
                server.Start();
                try
                {
                    File.WriteAllText(Places.Stopped, "");
                }
                catch (Exception)
                {
                }
                app.Run();
                server.Stop();
            }
        }
    }
}
