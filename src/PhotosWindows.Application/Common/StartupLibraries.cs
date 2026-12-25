namespace PhotosWindows.Application.Common;

/// <summary>
/// The libraries that every start of the app loads, which it opens ahead (see StartupFiles). A constant: reading it loads
/// nothing. The UI test S01 fails when it gets old.
/// </summary>
public static class StartupLibraries
{
    /// <summary>What is already loaded when the app can do something.</summary>
    public const string Earlier = "hostfxr hostpolicy coreclr clrjit System.Private.CoreLib System.Runtime System.Runtime.InteropServices PhotosWindows WinRT.Runtime";

    /// <summary>In the order they are needed, with the slowest first.</summary>
    public const string Names =
        "Microsoft.Windows.SDK.NET Microsoft.WinUI Microsoft.UI.Xaml PhotosWindows.Infrastructure PhotosWindows.Application PhotosWindows.Platform.Windows PhotosWindows.Domain PhotosWindows.Imaging "
        + "PhotosWindows.MachineLearning Microsoft.UI.Xaml.Controls Microsoft.WindowsAppRuntime Microsoft.Windows.ApplicationModel.Resources.Projection Microsoft.Windows.ApplicationModel.Resources MRM "
        + "Microsoft.Internal.FrameworkUdk Microsoft.UI.Windowing.Core CoreMessagingXP Microsoft.InteractiveExperiences.Projection System.Collections.Concurrent System.Collections System.ComponentModel "
        + "System.Threading System.Security.Cryptography System.Memory System.ObjectModel System.Linq System.Private.Uri System.Diagnostics.Process System.ComponentModel.Primitives System.Text.Json "
        + "System.Text.RegularExpressions System.Text.Encodings.Web System.Text.Encoding.Extensions System.Numerics.Vectors System.Diagnostics.Tracing System.Threading.Thread Microsoft.Win32.Primitives "
        + "Microsoft.Extensions.DependencyInjection Microsoft.Extensions.DependencyInjection.Abstractions Microsoft.Extensions.Logging Microsoft.Extensions.Logging.Abstractions Microsoft.Extensions.Options "
        + "CommunityToolkit.Mvvm Dapper Microsoft.Data.Sqlite SQLitePCLRaw.batteries_v2 SQLitePCLRaw.provider.e_sqlite3 SQLitePCLRaw.core e_sqlite3 System.Data.Common System.ComponentModel.TypeConverter "
        + "netstandard System.Linq.Expressions System.Reflection.Emit System.Reflection.Emit.Lightweight System.Reflection.Primitives System.Reflection.Emit.ILGeneration System.Private.Xml System.Xml.ReaderWriter "
        + "System.Xml.XDocument System.Private.Xml.Linq System.Diagnostics.DiagnosticSource System.Net.Http dcompi Microsoft.UI.Composition.OSSupport dwmcorei marshal Microsoft.InputStateManager Microsoft.UI.Input "
        + "Microsoft.UI.Windowing wuceffectsi Microsoft.UI Microsoft.UI.Xaml.Phone Microsoft.DirectManipulation WinUIEdit System.IO.Pipelines System.Threading.Tasks.Parallel System.Threading.ThreadPool "
        + "System.Runtime.CompilerServices.Unsafe";
}
