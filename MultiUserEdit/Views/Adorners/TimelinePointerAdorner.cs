using AvalonDock.Controls;
using AvalonDock.Layout;
using MultiUserEdit.Commons;
using MultiUserEdit.Commons.Models;
using MultiUserEdit.Settings;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using YukkuriMovieMaker.Settings;
using YukkuriMovieMaker.ViewModels;
using YukkuriMovieMaker.Views;

namespace MultiUserEdit.Views.Adorners
{
    internal sealed class TimelinePointerAdorner : Adorner
    {
        private static readonly Geometry Arrow = CreateArrow();
        private static readonly Pen ArrowOutline = CreateOutline();
        private static readonly Point NameOffset = new(12, 15);
        private const double NameSize = 11;

        private sealed class PointerVisual
        {
            public DrawingVisual Visual { get; }
            public TranslateTransform Position { get; } = new();
            public string Name { get; set; } = string.Empty;
            public Color Color { get; set; }
            public double Dpi { get; set; }

            public PointerVisual() => Visual = new DrawingVisual { Transform = Position };
        }

        private readonly CollaborationSession session;
        private readonly FrameworkElement pointerArea;
        private readonly VisualCollection children;
        private readonly Dictionary<Guid, PointerVisual> visuals = [];
        private readonly DispatcherTimer idleTimer;
        private TimelineViewModel? timelineViewModel;
        private IDisposable? viewportSubscription;
        private Window? window;
        private LayoutContent? pane;
        private bool isAnimating;
        private bool isPointerInside;
        private bool reportScheduled;

        public TimelinePointerAdorner(FrameworkElement adornedElement, CollaborationSession session) : base(adornedElement)
        {
            this.session = session;
            pointerArea = VisualTreeHelperExtensions.FindVisualParent<TimelineView>(adornedElement) ?? adornedElement;
            children = new VisualCollection(this);
            IsHitTestVisible = false;
            ClipToBounds = true;

            idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            idleTimer.Tick += IdleTimer_Tick;

            session.PointerMoved += StartAnimation;
            session.Participants.CollectionChanged += Participants_CollectionChanged;
            YMMSettings.Default.PropertyChanged += YMMSettings_PropertyChanged;
            MultiUserEditSettings.Default.PropertyChanged += Settings_PropertyChanged;
            adornedElement.DataContextChanged += AdornedElement_DataContextChanged;
            pointerArea.AddHandler(PreviewMouseMoveEvent, new MouseEventHandler(PointerArea_MouseMove), true);
            pointerArea.MouseLeave += PointerArea_MouseLeave;
            pointerArea.Loaded += PointerArea_Loaded;

            ObserveTimeline();
            ObserveActivation();
            StartAnimation();
        }

        public void Detach()
        {
            session.PointerMoved -= StartAnimation;
            session.Participants.CollectionChanged -= Participants_CollectionChanged;
            YMMSettings.Default.PropertyChanged -= YMMSettings_PropertyChanged;
            MultiUserEditSettings.Default.PropertyChanged -= Settings_PropertyChanged;
            ((FrameworkElement)AdornedElement).DataContextChanged -= AdornedElement_DataContextChanged;
            pointerArea.RemoveHandler(PreviewMouseMoveEvent, new MouseEventHandler(PointerArea_MouseMove));
            pointerArea.MouseLeave -= PointerArea_MouseLeave;
            pointerArea.Loaded -= PointerArea_Loaded;

            StopObservingActivation();
            viewportSubscription?.Dispose();
            StopAnimation();
            idleTimer.Stop();
            HidePointer();
        }

        protected override int VisualChildrenCount => children.Count;

        protected override Visual GetVisualChild(int index) => children[index];

        private void ObserveTimeline()
        {
            viewportSubscription?.Dispose();
            timelineViewModel = DisplayedTimeline.FindViewModel(AdornedElement);
            viewportSubscription = timelineViewModel?.Viewport.Subscribe(new ChangeObserver<Rect>(OnScaleChanged));
        }

        private void ObserveActivation()
        {
            StopObservingActivation();

            window = Window.GetWindow(pointerArea);
            pane = VisualTreeHelperExtensions.FindVisualParent<LayoutDocumentControl>(pointerArea)?.Model;
            window?.Activated += OnActivationChanged;
            window?.Deactivated += OnActivationChanged;
            pane?.IsActiveChanged += OnActivationChanged;
        }

        private void StopObservingActivation()
        {
            window?.Activated -= OnActivationChanged;
            window?.Deactivated -= OnActivationChanged;
            pane?.IsActiveChanged -= OnActivationChanged;
            window = null;
            pane = null;
        }

        private bool IsTimelineActive => window is { IsActive: true } && pane is { IsActive: true };

        private static bool IsDraggingItem => Mouse.Captured is TimelineItemView;

        private void PointerArea_Loaded(object sender, RoutedEventArgs e) => ObserveActivation();

        private void OnActivationChanged(object? sender, EventArgs e)
        {
            if (pointerArea.IsMouseOver) ReportPointer();
            else HidePointer();
        }

        private void AdornedElement_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            ObserveTimeline();
            OnScaleChanged();
        }

        private void YMMSettings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(YMMSettings.TimelineZoom) or nameof(YMMSettings.LayerHeight)) OnScaleChanged();
        }

        private void Settings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(MultiUserEditSettings.SharePointer)) return;

            if (!MultiUserEditSettings.Default.SharePointer) HidePointer();
            StartAnimation();
        }

        private void Participants_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => StartAnimation();

        private void OnScaleChanged()
        {
            PlacePointers();

            if (!isPointerInside || reportScheduled) return;
            reportScheduled = true;
            Dispatcher.InvokeAsync(() =>
            {
                reportScheduled = false;
                if (isPointerInside) ReportPointer();
            }, DispatcherPriority.Loaded);
        }

        private void PointerArea_MouseMove(object sender, MouseEventArgs e) => ReportPointer();

        private void PointerArea_MouseLeave(object sender, MouseEventArgs e) => HidePointer();

        private void ReportPointer()
        {
            if (!IsTimelineActive || IsDraggingItem)
            {
                HidePointer();
                return;
            }

            var position = Mouse.GetPosition(AdornedElement);
            var index = DisplayedTimeline.GetIndex(session, timelineViewModel);
            if (timelineViewModel == null || index < 0 || !new Rect(RenderSize).Contains(position))
            {
                HidePointer();
                return;
            }

            isPointerInside = true;
            var viewport = timelineViewModel.Viewport.Value;
            session.ReportPointer(TimelinePointer.FromCanvas(index, position + (Vector)viewport.TopLeft));
        }

        private void HidePointer()
        {
            if (!isPointerInside) return;

            isPointerInside = false;
            session.ReportPointer(null);
        }

        private void StartAnimation()
        {
            if (isAnimating) return;

            isAnimating = true;
            CompositionTarget.Rendering += CompositionTarget_Rendering;
        }

        private void StopAnimation()
        {
            if (!isAnimating) return;

            isAnimating = false;
            CompositionTarget.Rendering -= CompositionTarget_Rendering;
        }

        private void CompositionTarget_Rendering(object? sender, EventArgs e)
        {
            if (PlacePointers()) return;

            StopAnimation();
            if (visuals.Count > 0) idleTimer.Start();
        }

        private void IdleTimer_Tick(object? sender, EventArgs e)
        {
            PlacePointers();
            if (visuals.Count == 0) idleTimer.Stop();
        }

        private bool PlacePointers()
        {
            var isMoving = false;
            var shown = new HashSet<Guid>();
            var index = DisplayedTimeline.GetIndex(session, timelineViewModel);

            if (timelineViewModel != null && index >= 0 && MultiUserEditSettings.Default.SharePointer)
            {
                var now = CollaborationSession.PointerClock;
                var viewport = timelineViewModel.Viewport.Value;
                var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

                foreach (var participant in session.Participants)
                {
                    if (participant.Status == UserStatus.Disconnected || session.FindPointerTrack(participant.UserId) is not { } track) continue;

                    var pointer = track.GetPointer(now, out var moving);
                    isMoving |= moving;
                    if (pointer is not { } shownPointer || shownPointer.TimelineIndex != index) continue;

                    var position = shownPointer.ToCanvas() - (Vector)viewport.TopLeft;
                    if (!new Rect(RenderSize).Contains(position)) continue;

                    shown.Add(participant.UserId);
                    var visual = GetVisual(participant, dpi);
                    visual.Position.X = position.X;
                    visual.Position.Y = position.Y;
                }
            }

            foreach (var userId in visuals.Keys.Where(userId => !shown.Contains(userId)).ToList())
            {
                children.Remove(visuals[userId].Visual);
                visuals.Remove(userId);
            }

            return isMoving;
        }

        private PointerVisual GetVisual(Participant participant, double dpi)
        {
            if (!visuals.TryGetValue(participant.UserId, out var visual))
            {
                visual = new PointerVisual();
                visuals[participant.UserId] = visual;
                children.Add(visual.Visual);
            }

            if (visual.Name == participant.UserName && visual.Color == participant.ThemeColor && visual.Dpi == dpi) return visual;

            visual.Name = participant.UserName;
            visual.Color = participant.ThemeColor;
            visual.Dpi = dpi;

            var brush = AdornerDrawing.CreateBrush(participant.ThemeColor, 1.0);
            var text = AdornerDrawing.CreateText(participant.UserName, NameSize, AdornerDrawing.GetReadableForeground(participant.ThemeColor), dpi);
            using var drawing = visual.Visual.RenderOpen();
            drawing.DrawRectangle(brush, null, new Rect(NameOffset, new Size(text.Width + 8, text.Height + 2)));
            drawing.DrawText(text, NameOffset + new Vector(4, 1));
            drawing.DrawGeometry(brush, ArrowOutline, Arrow);
            return visual;
        }

        private static Geometry CreateArrow()
        {
            var arrow = Geometry.Parse("M0,0 L0,16 L4,12.5 L6.5,18 L9,17 L6.5,11.5 L11.5,11.5 Z");
            arrow.Freeze();
            return arrow;
        }

        private static Pen CreateOutline()
        {
            var pen = new Pen(Brushes.White, 1) { LineJoin = PenLineJoin.Round };
            pen.Freeze();
            return pen;
        }
    }
}
