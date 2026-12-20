using System;
using Foundation;
using UIKit;

UIApplication.Main(args, null, typeof(AppDelegate));

[Register("AppDelegate")]
public sealed class AppDelegate : UIApplicationDelegate {
    public override UIWindow? Window { get; set; }

    public override bool FinishedLaunching(UIApplication app, NSDictionary? opts) {
        var vc = new UIViewController();
        vc.View!.BackgroundColor = UIColor.SystemBackground;
        var buildLabel = new UILabel { Text = global::BuildIdentity.Label, Lines = 0, TranslatesAutoresizingMaskIntoConstraints = false };
        var label = new UITextView { Text = "DOCS: NOT RUN", Editable = false, Selectable = true, ScrollEnabled = true,
            TranslatesAutoresizingMaskIntoConstraints = false, Font = UIFont.SystemFontOfSize(15) };
        var button = UIButton.FromType(UIButtonType.System);
        button.TranslatesAutoresizingMaskIntoConstraints = false;
        button.SetTitle("Test AirspirePair.zip in Documents", UIControlState.Normal);
        var choose = UIButton.FromType(UIButtonType.System);
        choose.TranslatesAutoresizingMaskIntoConstraints = false;
        choose.SetTitle("Choose AirspirePair.zip (offline)", UIControlState.Normal);
        var pickerLabel = new UITextView { Text = "PICKER: NOT RUN", Editable = false, Selectable = true, ScrollEnabled = true,
            TranslatesAutoresizingMaskIntoConstraints = false, Font = UIFont.SystemFontOfSize(15) };
        vc.View.AddSubviews(buildLabel, label, button, choose, pickerLabel);
        choose.TouchUpInside += (_, _) => {
            try {
                var picker = new UIDocumentPickerViewController(new[] { UniformTypeIdentifiers.UTTypes.Data }, asCopy: false);
                picker.AllowsMultipleSelection = false;
                pickerDelegate = new LocalPicker(pickerLabel);
                picker.Delegate = pickerDelegate;
                vc.PresentViewController(picker, true, null);
            } catch (Exception) { pickerLabel.Text = "PICKER: BLOCKED PRESENTATION"; }
        };
        var guide = vc.View.SafeAreaLayoutGuide;
        NSLayoutConstraint.ActivateConstraints(new[] {
            buildLabel.TopAnchor.ConstraintEqualTo(guide.TopAnchor, 16),
            buildLabel.LeadingAnchor.ConstraintEqualTo(guide.LeadingAnchor, 24),
            buildLabel.TrailingAnchor.ConstraintEqualTo(guide.TrailingAnchor, -24),
            button.TopAnchor.ConstraintEqualTo(buildLabel.BottomAnchor, 12),
            button.LeadingAnchor.ConstraintEqualTo(guide.LeadingAnchor, 24),
            label.TopAnchor.ConstraintEqualTo(button.BottomAnchor, 24),
            label.LeadingAnchor.ConstraintEqualTo(button.LeadingAnchor),
            label.TrailingAnchor.ConstraintEqualTo(guide.TrailingAnchor, -24),
            choose.TopAnchor.ConstraintEqualTo(label.BottomAnchor, 12),
            choose.LeadingAnchor.ConstraintEqualTo(button.LeadingAnchor),
            pickerLabel.TopAnchor.ConstraintEqualTo(choose.BottomAnchor, 24),
            pickerLabel.LeadingAnchor.ConstraintEqualTo(button.LeadingAnchor),
            pickerLabel.TrailingAnchor.ConstraintEqualTo(guide.TrailingAnchor, -24),
            pickerLabel.BottomAnchor.ConstraintEqualTo(guide.BottomAnchor, -16),
            pickerLabel.HeightAnchor.ConstraintEqualTo(label.HeightAnchor)
        });
        button.TouchUpInside += (_, _) => {
            try {
                var urls = NSFileManager.DefaultManager.GetUrls(NSSearchPathDirectory.DocumentDirectory, NSSearchPathDomain.User);
                var native = urls.Length == 1 && urls[0].IsFileUrl ? urls[0].Path : null;
                if (string.IsNullOrWhiteSpace(native) || !System.IO.Path.IsPathFullyQualified(native)) {
                    label.Text = "DOCS DIAG\nBLOCKED: DOCUMENTS NOT RESOLVED";
                    return;
                }
                var managed = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify);
                var relation = string.IsNullOrWhiteSpace(managed) ? "MANAGED UNRESOLVED" :
                    string.Equals(native.TrimEnd('/'), managed.TrimEnd('/'), StringComparison.Ordinal) ?
                    "RESOLVERS MATCH" : "RESOLVERS DIFFER";
                label.Text = $"DOCS DIAG: {relation}\n{PinnedLoader.Check(native)}";
            } catch (Exception) {
                label.Text = "BLOCKED: HOST";
            }
        };
        Window = new UIWindow(UIScreen.MainScreen.Bounds) { RootViewController = vc };
        Window.MakeKeyAndVisible();
        return true;
    }

    private LocalPicker? pickerDelegate;
    private sealed class LocalPicker : UIDocumentPickerDelegate {
        private readonly UITextView label;
        internal LocalPicker(UITextView label) => this.label = label;
        public override void WasCancelled(UIDocumentPickerViewController controller) =>
            label.Text = "PICKER: CANCELLED";

        public override void DidPickDocument(UIDocumentPickerViewController controller, NSUrl[] urls) {
            try {
                if (urls.Length != 1 || !urls[0].IsFileUrl || urls[0].Path is not string path) {
                    label.Text = "PICKER: REJECTED SELECTION"; return;
                }
                var url = urls[0];
                var dirs = NSFileManager.DefaultManager.GetUrls(NSSearchPathDirectory.DocumentDirectory, NSSearchPathDomain.User);
                var docs = dirs.Length == 1 && dirs[0].IsFileUrl ? dirs[0].Path : null;
                if (!PinnedLoader.IsExactFixturePath(path) || NSFileManager.DefaultManager.IsUbiquitous(url)) {
                    label.Text = "PICKER: REJECTED NAME OR CLOUD ITEM"; return;
                }
                bool access = url.StartAccessingSecurityScopedResource();
                if (!access) {
                    label.Text = PinnedLoader.IsExactLocalSelection(docs, path) ?
                        $"PICKER OWN DOCS: {PinnedLoader.CheckFile(path)}" : "PICKER: BLOCKED SECURITY SCOPE";
                    return;
                }
                try {
                    using var reader = new NSFileCoordinator(null);
                    string result = "BLOCKED: NO COORDINATED READ";
                    reader.CoordinateRead(url, (NSFileCoordinatorReadingOptions)0, out var error, scoped => {
                        var coordinatedPath = scoped.IsFileUrl ? scoped.Path : null;
                        result = PinnedLoader.IsExactFixturePath(coordinatedPath) && !NSFileManager.DefaultManager.IsUbiquitous(scoped) ?
                            PinnedLoader.CheckFile(coordinatedPath!) : "REJECTED: COORDINATED LOCATION OR NAME";
                    });
                    label.Text = error is null ? $"PICKER: {result}" : "PICKER: BLOCKED FILE COORDINATION";
                } finally { url.StopAccessingSecurityScopedResource(); }
            } catch (Exception) { label.Text = "PICKER: BLOCKED HOST"; }
        }
    }
}
