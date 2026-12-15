#nullable disable
using System;
using OpenGLES;
using UIKit;

namespace ExzileGames.MonoGame.Mobile;

internal static class IosGraphicsGuard
{
    // MonoGame still uses OpenGL ES and creates its context from a UIKit callback.
    // Probe the same APIs before attaching the view so failures stay in managed code.
#pragma warning disable CA1422
    internal static Exception GetGraphicsStartupFailure()
    {
        var gles3Failure = TryCreateGraphicsContext(EAGLRenderingAPI.OpenGLES3);
        if (gles3Failure == null)
            return null;

        var gles2Failure = TryCreateGraphicsContext(EAGLRenderingAPI.OpenGLES2);
        return gles2Failure == null ? null : new AggregateException(
            "iOS graphics startup failed while creating an OpenGL ES context.",
            gles3Failure, gles2Failure);
    }

    private static Exception TryCreateGraphicsContext(EAGLRenderingAPI api)
    {
        try
        {
            using var context = new EAGLContext(api);
            return context.Handle == IntPtr.Zero
                ? new InvalidOperationException($"iOS returned no context for {api}.")
                : null;
        }
        catch (Exception exception)
        {
            return new InvalidOperationException($"iOS could not create a context for {api}.", exception);
        }
    }
#pragma warning restore CA1422

    internal static UIWindow CreateFallbackWindow(UIWindowScene scene)
    {
        var controller = new UIViewController();
        var view = controller.View;
        view.BackgroundColor = OperatingSystem.IsIOSVersionAtLeast(13) ? UIColor.SystemBackground : UIColor.White;

        var message = new UILabel
        {
            Text = "The game couldn’t start its graphics. Close and reopen the game to try again.",
            TextColor = OperatingSystem.IsIOSVersionAtLeast(13) ? UIColor.Label : UIColor.Black,
            Font = UIFont.PreferredBody,
            AdjustsFontForContentSizeCategory = true,
            TextAlignment = UITextAlignment.Center,
            Lines = 0,
            TranslatesAutoresizingMaskIntoConstraints = false
        };
        view.AddSubview(message);
        var safeArea = view.SafeAreaLayoutGuide;
        NSLayoutConstraint.ActivateConstraints(new[]
        {
            message.LeadingAnchor.ConstraintEqualTo(safeArea.LeadingAnchor, 24),
            message.TrailingAnchor.ConstraintEqualTo(safeArea.TrailingAnchor, -24),
            message.CenterYAnchor.ConstraintEqualTo(safeArea.CenterYAnchor)
        });

        var window = !OperatingSystem.IsIOSVersionAtLeast(13) || scene == null ? new UIWindow(UIScreen.MainScreen.Bounds) : new UIWindow(scene);
        window.RootViewController = controller;
        return window;
    }
}
