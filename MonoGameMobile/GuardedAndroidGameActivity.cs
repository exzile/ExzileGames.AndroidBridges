#nullable disable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Android.Content;
using Android.Hardware;
using Android.Views;
using Microsoft.Xna.Framework;

namespace ExzileGames.MonoGame.Mobile
{
    /// <summary>Guard MonoGame Android callbacks during activity and game replacement.</summary>
    public class GuardedAndroidGameActivity : AndroidGameActivity
    {
        private BroadcastReceiver _frameworkScreenReceiver;
        private ScreenReceiverGuard _screenReceiverGuard;

        // Enable only after Run has initialized the window; disable before stopping/disposal.
        private static GuardedAndroidGameActivity _owner;
        private volatile Game _runningGame;

        private void ReleaseRunningGame()
        {
            var game = _runningGame;
            if (game == null) return;
            RunningGame = null;
            // Stop the frame pump before Dispose clears MonoGame's process-wide Game.Instance.
            (game.Services.GetService(typeof(View)) as MonoGameAndroidGameView)?.Stop();
            game.Dispose();
            SetFrameworkGame(this, null);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Game")]
        private static extern void SetFrameworkGame(AndroidGameActivity activity, Game game);
        protected Game RunningGame
        {
            get => _runningGame;
            set
            {
                _runningGame = value;
                if (!_resumed || _orientationGuard == null) return;
                if (CanDispatchGameEvent && _orientationGuard.CanDetectOrientation()) _orientationGuard.Enable();
                else _orientationGuard.Disable();
            }
        }

        private OrientationEventListener _frameworkOrientation;
        private OrientationGuard _orientationGuard;
        private volatile bool _resumed, _focused;
        protected bool GameWindowInactive => !_resumed || !_focused;

        public override void OnWindowFocusChanged(bool hasFocus)
        {
            _focused = hasFocus;
            base.OnWindowFocusChanged(hasFocus);
        }

        // MonoGame 3.8.6.1 routes the callback to its process-wide game singleton.
        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "get_Instance")]
        private static extern Game CurrentFrameworkGame(Game declaringType);

        private bool CanDispatchGameEvent => RunningGame != null
            && ReferenceEquals(RunningGame, CurrentFrameworkGame(null))
            && ReferenceEquals(Game.Activity, this) && !IsFinishing && !IsDestroyed;

        [DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicFields, typeof(AndroidGameActivity))]
        protected override void OnCreate(Android.OS.Bundle savedInstanceState)
        {
            _owner?.ReleaseRunningGame();
            base.OnCreate(savedInstanceState);
            _owner = this;
            // MonoGame keeps its orientation listener private. Forward to that same listener
            // to preserve its rotation lock, supported orientations and graphics updates.
            _frameworkOrientation = (OrientationEventListener)typeof(AndroidGameActivity)
                .GetField("_orientationListener", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(this);
            _orientationGuard = new OrientationGuard(this);

        }

        protected override void OnResume()
        {
            base.OnResume();
            // The base registers its unguarded listener on this same UI looper. Replace the
            // registration before returning to the looper, before it can deliver a sample.
            _frameworkOrientation.Disable();
            _resumed = true;
            if (CanDispatchGameEvent && _orientationGuard.CanDetectOrientation())
                _orientationGuard.Enable();
        }

        protected override void OnPause()
        {
            _resumed = false;
            _orientationGuard.Disable();
            base.OnPause();
        }

        protected override void OnDestroy()
        {
            _resumed = false;
            _orientationGuard.Disable();
            ReleaseRunningGame();
            if (ReferenceEquals(_owner, this)) _owner = null;
            base.OnDestroy();
        }

        private sealed class OrientationGuard(GuardedAndroidGameActivity owner)
            : OrientationEventListener(owner, SensorDelay.Ui)
        {
            public override void OnOrientationChanged(int orientation)
            {
                if (owner._resumed && owner.CanDispatchGameEvent)
                    owner._frameworkOrientation.OnOrientationChanged(orientation);
            }
        }

        public override Intent RegisterReceiver(BroadcastReceiver receiver, IntentFilter filter)
        {
            if (receiver?.GetType().FullName == "Microsoft.Xna.Framework.ScreenReceiver")
            {
                _frameworkScreenReceiver = receiver;
                _screenReceiverGuard = new ScreenReceiverGuard(this, receiver);
                return base.RegisterReceiver(_screenReceiverGuard, filter);
            }
            return base.RegisterReceiver(receiver, filter);
        }

        public override void UnregisterReceiver(BroadcastReceiver receiver)
        {
            if (receiver != null && ReferenceEquals(receiver, _frameworkScreenReceiver))
            {
                RunningGame = null;
                base.UnregisterReceiver(_screenReceiverGuard);
                _frameworkScreenReceiver = null;
                _screenReceiverGuard = null;
                return;
            }
            base.UnregisterReceiver(receiver);
        }

        private sealed class ScreenReceiverGuard : BroadcastReceiver
        {
            private readonly GuardedAndroidGameActivity _owner;
            private readonly BroadcastReceiver _receiver;

            public ScreenReceiverGuard(GuardedAndroidGameActivity owner, BroadcastReceiver receiver)
            {
                _owner = owner;
                _receiver = receiver;
            }

            public override void OnReceive(Context context, Intent intent)
            {
                // The stock callback dereferences Game.Instance.Window without a null check.
                // A DOB dialog can outlive lock/unlock; an old activity can also outlive its game.
                if (!_owner.CanDispatchGameEvent)
                {
                    Android.Util.Log.Info("GameLifecycle", "Skipped screen event without a live game: " + intent?.Action);
                    return;
                }
                _receiver.OnReceive(context, intent);
            }
        }
    }
}
