// Shared product identity and packaged file version
using System;
using System.Reflection;

namespace Win10ExplorerKit.App
{
    internal static class ProductInfo
    {
        // Product name is invariant across all locales and installer surfaces
        public const string Name = "Win10 Explorer Kit";

        public static Version FileVersion { get; } = new Version(typeof(ProductInfo).Assembly
            .GetCustomAttribute<AssemblyFileVersionAttribute>().Version);
    }
}
