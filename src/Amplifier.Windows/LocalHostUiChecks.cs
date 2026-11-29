using Amplifier.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Amplifier.Windows;

/// Native presentation checks only: no setup click, task, network or credential.
internal static class LocalHostUiChecks
{
    internal static void Run(string evidence)
    {
        var root = Path.Combine(evidence, "local-setup-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var full in new[] { false, true })
            {
                var application = Path.Combine(root, full ? "full" : "client-only");Directory.CreateDirectory(application);
                if (full)
                {
                    var host = Path.Combine(application, "support", "host");Directory.CreateDirectory(host);
                    var source = new string('a', 40);var hash = new string('b', 64);
                    File.WriteAllText(Path.Combine(host, "delivery.json"), JsonSerializer.Serialize(new {
                        schema_version = 1, version = "1.2.3", source, target = "windows-x86_64",
                        asset_name = "amplifier-unified-1.2.3-windows-x86_64.zip", archive_sha256 = hash, manifest_sha256 = hash }));
                    File.WriteAllText(Path.Combine(host, "setup.json"), JsonSerializer.Serialize(new {
                        schema_version = 1, version = "1.2.3", source, asset_name = "AmplifierUnifiedSetup-1.2.3-windows-x64.exe", sha256 = hash, bytes = 20 }));
                }
                using var controller = new ClientController(Path.Combine(application, "state"), localSetup: new LocalHostSetup(application));
                var window = new SettingsWindow(controller);
                try
                {
                    window.Measure(new Size(720, 610));window.Arrange(new Rect(0, 0, 720, 610));
                    var buttons = Children(window).OfType<Button>().ToArray();
                    var local = buttons.Where(x => AutomationProperties.GetName(x) == "Set up Amplifier on this PC").ToArray();
                    var remote = buttons.Count(x => AutomationProperties.GetName(x) == "Open an Amplifier connection file");
                    if (local.Length != (full ? 1 : 0) || remote != (full ? 1 : 0) || !buttons.Any(x => x.Content is string text && text == "Connect in browser"))
                        throw new InvalidDataException("Full and client-only setup choices differ from the contract.");
                }
                finally { window.Close(); }
            }
        }
        finally { Directory.Delete(root, true); }
    }
    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        { yield return child;foreach (var descendant in Children(child)) yield return descendant; }
    }
}
