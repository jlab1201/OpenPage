using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Win32;

namespace OpenPage.Services;

/*
 * Theme (View › Theme, File › Options › General): Light, Dark or "Use system setting" (Windows' app mode).
 *
 * Themes/Light.xaml and Themes/Dark.xaml define the same brush keys; one of them is the first merged dictionary of the
 * application resources and is swapped at runtime, so everything that refers to a key with DynamicResource (XAML) or
 * SetResourceReference / Theme.Bind (code) follows instantly. Dark.xaml also overrides the SystemColors keys and has
 * implicit styles for the standard controls (buttons, check boxes, combo boxes, text boxes, scroll bars, menus,
 * tool tips, tabs) whose Aero2 templates hard-code light colors. Light.xaml keeps the standard Windows look.
 *
 * Code-built UI that draws itself (rulers, page canvas, picture icons, backstage) reads Theme.Brush(key) and rebuilds or
 * re-renders on Theme.Changed.
 *
 * The page stays white in both themes. "Switch Modes" (dark page) is display only: a pixel shader on the page layers
 * (DarkPageEffect) maps light to dark at render time. The document, saving, printing/PDF and undo never see it.
 */
public static class Theme
{
    public const string Light = "light";
    public const string Dark = "dark";
    public const string UseSystem = "system";

    private static ResourceDictionary _light, _dark;

    /// <summary>What the user chose: light, dark or system.</summary>
    public static string Setting { get; private set; } = UseSystem;

    /// <summary>The theme in effect (Setting resolved against Windows' app mode).</summary>
    public static bool IsDark { get; private set; }

    /// <summary>Switch Modes: the page is shown dark (only while the dark theme is in effect, like Word).</summary>
    public static bool DarkPageRequested { get; private set; }

    public static bool DarkPage => IsDark && DarkPageRequested;

    /// <summary>Raised after the theme or the page mode changed (UI thread).</summary>
    public static event Action Changed;

    public static ResourceDictionary LightDictionary => _light ??= Load("Light");
    public static ResourceDictionary DarkDictionary => _dark ??= Load("Dark");

    private static ResourceDictionary Load(string name) =>
        new() { Source = new Uri($"pack://application:,,,/OpenPage;component/Themes/{name}.xaml", UriKind.Absolute) };

    public static string Normalize(string setting) => setting?.Trim().ToLowerInvariant() switch
    {
        "light" => Light,
        "dark" => Dark,
        _ => UseSystem,
    };

    /// <summary>Display name for menus and the Options combo.</summary>
    public static string DisplayName(string setting) => Normalize(setting) switch
    {
        Light => "Light",
        Dark => "Dark",
        _ => "Use system setting",
    };

    /// <summary>Windows' "Choose your default app mode" (read only). True when apps should be light (also when unknown).</summary>
    public static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int v || v != 0;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Test hook: replaces the registry read (null = real registry).</summary>
    public static Func<bool> SystemLightOverride { get; set; }

    private static bool SystemLight() => SystemLightOverride?.Invoke() ?? SystemUsesLightTheme();

    public static bool Resolve(string setting) => Normalize(setting) switch
    {
        Dark => true,
        Light => false,
        _ => !SystemLight(),
    };

    private static bool _installed;

    /// <summary>Called once at startup (before the main window is created): merges the theme dictionary.</summary>
    public static void Install(string setting, bool darkPage)
    {
        Setting = Normalize(setting);
        DarkPageRequested = darkPage;
        IsDark = Resolve(Setting);
        var merged = Application.Current.Resources.MergedDictionaries;
        merged.Insert(0, IsDark ? DarkDictionary : LightDictionary);
        if (_installed) return;
        _installed = true;
        // Dark title bars for every window of the app (Windows 10 2004+ / 11).
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => ApplyTitleBar((Window)s)));
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    /// <summary>Applies a theme setting (light / dark / system) instantly.</summary>
    public static void Apply(string setting)
    {
        Setting = Normalize(setting);
        SetDark(Resolve(Setting));
    }

    public static void SetDarkPage(bool on)
    {
        if (DarkPageRequested == on) return;
        DarkPageRequested = on;
        Changed?.Invoke();
    }

    private static void SetDark(bool dark)
    {
        var app = Application.Current;
        if (app == null) return;
        var merged = app.Resources.MergedDictionaries;
        var wanted = dark ? DarkDictionary : LightDictionary;
        var changed = IsDark != dark || !merged.Contains(wanted);
        IsDark = dark;
        if (!changed) return;
        var index = merged.IndexOf(dark ? LightDictionary : DarkDictionary);
        if (index >= 0) merged[index] = wanted; else merged.Insert(0, wanted);
        foreach (Window w in app.Windows) ApplyTitleBar(w);
        Changed?.Invoke();
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)) return;
        var app = Application.Current;
        app?.Dispatcher.BeginInvoke(() => { if (Setting == UseSystem) SetDark(Resolve(UseSystem)); });
    }

    // ---- Brushes for code ----

    /// <summary>The current theme's brush for a key (Themes/Light.xaml / Dark.xaml).</summary>
    public static Brush Brush(string key) => Application.Current?.TryFindResource(key) as Brush ?? Brushes.Magenta;

    public static Color Color(string key) => (Brush(key) as SolidColorBrush)?.Color ?? Colors.Magenta;

    /// <summary>Makes a property follow a theme key (like DynamicResource in XAML).</summary>
    public static T Bind<T>(this T element, DependencyProperty property, object key) where T : FrameworkElement
    {
        element.SetResourceReference(property, key);
        return element;
    }

    /// <summary>For trigger setters built in code: a value that follows the theme key.</summary>
    public static DynamicResourceExtension Ref(string key) => new(key);

    /// <summary>Keeps a subtree in the light palette (paper-like previews and comment cards on a dark window).</summary>
    public static T AlwaysLight<T>(this T element) where T : FrameworkElement
    {
        if (!element.Resources.MergedDictionaries.Contains(LightDictionary)) element.Resources.MergedDictionaries.Add(LightDictionary);
        return element;
    }

    /// <summary>A paper-like preview (white, black text) inside a themed dialog.</summary>
    public static T Paper<T>(this T element) where T : FrameworkElement
    {
        System.Windows.Documents.TextElement.SetForeground(element, Brushes.Black);
        return element.AlwaysLight();
    }

    // ---- Title bar ----

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static void ApplyTitleBar(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            int on = IsDark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
        }
        catch
        {
            // Older Windows: the title bar keeps its color.
        }
    }

    // ---- Dark page ----

    private static DarkPageEffect _pageEffect;

    /// <summary>The shared render-time effect for the page layers (null when the page is shown white).</summary>
    public static Effect PageEffect => DarkPage ? _pageEffect ??= new DarkPageEffect() : null;

    /// <summary>What the dark page shows for a page color (the shader's formula, for tests and the contrast check).</summary>
    public static System.Windows.Media.Color DarkPageColor(System.Windows.Media.Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double l = 0.299 * r + 0.587 * g + 0.114 * b, nl = 0.93 - 0.80 * l;
        byte F(double v) => (byte)Math.Round(Math.Clamp(v - l + nl, 0, 1) * 255);
        return System.Windows.Media.Color.FromRgb(F(r), F(g), F(b));
    }

    /// <summary>A gray brush that the dark page effect shows as the given key's (gray) color.</summary>
    public static Brush PagePreimage(string key)
    {
        var c = Color(key);
        var g = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        var v = (byte)Math.Round(Math.Clamp((0.93 - g) / 0.80, 0, 1) * 255);
        var b = new SolidColorBrush(System.Windows.Media.Color.FromRgb(v, v, v));
        b.Freeze();
        return b;
    }

    // ---- Contrast (WCAG 2) ----

    public static double Luminance(System.Windows.Media.Color c)
    {
        static double Lin(byte v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    public static double Contrast(System.Windows.Media.Color a, System.Windows.Media.Color b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }
}

/// <summary>
/// Switch Modes: maps the page's lightness (white paper → dark gray, black text → light gray) while keeping hues, at
/// render time only. ps_2_0 bytecode compiled from:
/// <code>
/// sampler2D input : register(s0);
/// float4 main(float2 uv : TEXCOORD) : COLOR {
///     float4 c = tex2D(input, uv); float a = max(c.a, 0.0001); float3 rgb = c.rgb / a;
///     float l = dot(rgb, float3(0.299, 0.587, 0.114)); float nl = 0.93 - 0.80 * l;
///     rgb = saturate(rgb - l + nl); return float4(rgb * c.a, c.a); }
/// </code>
/// </summary>
public sealed class DarkPageEffect : ShaderEffect
{
    private const string Bytecode = "AAL///7/HwBDVEFCHAAAAE8AAAAAAv//AQAAABwAAAAAAQAASAAAADAAAAADAAAAAQACADgAAAAAAAAAaW5wdXQAq6sEAAwAAQABAAEAAAAAAAAAcHNfMl8wAE1pY3Jvc29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQCrUQAABQAAD6CHFpk+okUWP9V46T0AAAAAUQAABQEAD6AXt9G4AEAcRs3MTD97FG4/HwAAAgAAAIAAAAOwHwAAAgAAAJAACA+gQgAAAwAAD4AAAOSwAAjkoAIAAAMBAAiAAAD/gAEAAKAGAAACAQABgAAA/4BYAAAEAQABgAEA/4ABAACAAQBVoAUAAAMCAAeAAADkgAEAAIAIAAADAQACgAIA5IAAAOSgBAAABAIAB4AAAOSAAQAAgAEAVYEEAAAEAgAIgAEAVYABAKqhAQD/oAIAAAMBABeAAgD/gAIA5IAFAAADAAAHgAAA/4ABAOSAAQAAAgAID4AAAOSA//8AAA==";

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(DarkPageEffect), 0);

    private static PixelShader _shader;

    public DarkPageEffect()
    {
        if (_shader == null)
        {
            _shader = new PixelShader();
            _shader.SetStreamSource(new System.IO.MemoryStream(Convert.FromBase64String(Bytecode)));
            _shader.Freeze();
        }
        PixelShader = _shader;
        UpdateShaderValue(InputProperty);
    }

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }
}
