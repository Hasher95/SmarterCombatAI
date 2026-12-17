using RimWorld;
using SmarterCombatAI.Control;
using UnityEngine;
using Verse;

namespace SmarterCombatAI.Interface
{
    /// <summary>
    /// The Tactics panel in a window of its own, for watching a pawn with nothing selected. It follows the combat pawn
    /// selected last and stays until it is unpinned.
    /// </summary>
    internal sealed class TacticsPinWindow : Window
    {
        private const float HeaderHeight = 30f;
        private const float IdleHeight = 74f;
        private readonly TacticsPanel panel = TacticsPanel.Shared;
        private readonly Vector2 corner;
        private Pawn pawn;
        private string name;
        private float nameWidth;

        private TacticsPinWindow(Pawn pawn, Vector2 corner)
        {
            this.pawn = pawn;
            this.corner = corner;
            layer = WindowLayer.GameUI;
            draggable = true;
            closeOnAccept = false;
            closeOnCancel = false;
            closeOnClickedOutside = false;
            focusWhenOpened = false;
            preventCameraMotion = false;
            onlyOneOfTypeAllowed = true;
        }

        internal static bool Pinned => Find.WindowStack.IsOpen(typeof(TacticsPinWindow));

        public override Vector2 InitialSize => new Vector2(TacticsPanel.Width, WantedHeight);

        protected override float Margin => 0f;

        /// <summary>A pawn that left the map or died has nothing to read; the window waits on it or on the next selection.</summary>
        private bool Live => pawn != null && pawn.Spawned;

        private static float LiveHeight
        {
            get
            {
                var inspect = (MainTabWindow_Inspect)MainButtonDefOf.Inspect.TabWindow;
                return HeaderHeight + TacticsPanel.Shared.Height(inspect.PaneTopY - HeaderHeight - 35f, pinned: true);
            }
        }

        private float WantedHeight => Live ? LiveHeight : HeaderHeight + IdleHeight;

        /// <summary>The Pin button of the tab and the Unpin button of the window, which are the same button.</summary>
        internal static void DrawToggle(Rect rect)
        {
            bool pinned = Pinned;
            if (!Widgets.ButtonText(rect, pinned ? "SCAUnpin".Translate() : "SCAPin".Translate()))
            {
                TooltipHandler.TipRegion(rect, pinned
                    ? "SCAUnpinHint".Translate()
                    : "SCAPinHint".Translate());
                return;
            }

            var inspect = (MainTabWindow_Inspect)MainButtonDefOf.Inspect.TabWindow;
            if (pinned)
            {
                Pawn shown = TacticsPanel.Shared.Pawn;
                Find.WindowStack.TryRemove(typeof(TacticsPinWindow), false);
                if (shown != null && Find.Selector.SingleSelectedThing == shown)
                    InspectPaneUtility.OpenTab(typeof(ITab_Pawn_SCA));
                return;
            }

            // The window takes the tab's place: same left edge, same bottom edge.
            float height = LiveHeight;
            float top = Mathf.Max(0f, inspect.PaneTopY - 30f - height);
            Find.WindowStack.Add(new TacticsPinWindow(TacticsPanel.Shared.Pawn, new Vector2(0f, top)));
            inspect.CloseOpenTab();
        }

        protected override void SetInitialSizeAndPosition() =>
            windowRect = new Rect(corner.x, corner.y, InitialSize.x, InitialSize.y).Rounded();

        public override void WindowUpdate()
        {
            base.WindowUpdate();
            if (Find.Selector.SingleSelectedThing is Pawn selected && selected != pawn && Coverage.TrackedRace(selected.def))
            {
                pawn = selected;
                name = null;
            }
            if (Live)
                panel.Show(pawn, reset: false);

            // The debug list opens upward, as it does on the tab, so the bottom edge stays where the player put it.
            float wanted = WantedHeight;
            if (wanted != windowRect.height)
            {
                windowRect.y = Mathf.Max(0f, windowRect.yMax - wanted);
                windowRect.height = wanted;
            }
        }

        public override void DoWindowContents(Rect area)
        {
            Widgets.DrawBoxSolid(new Rect(0f, 0f, area.width, HeaderHeight), Skin.Card);
            Rect title;
            using (new TextBlock(GameFont.Small, TextAnchor.MiddleLeft, false))
            {
                if (name == null)
                {
                    name = pawn == null ? "SCAPawnTab".Translate() : pawn.LabelShortCap;
                    nameWidth = Mathf.Min(Text.CalcSize(name).x, area.width - 120f);
                }

                // Only the name is a button, so the rest of the header is left to drag the window by.
                title = new Rect(14f, 0f, nameWidth, HeaderHeight);
                Widgets.Label(title, name);
            }

            if (Live)
            {
                Widgets.DrawHighlightIfMouseover(title);
                if (Widgets.ButtonInvisible(title))
                    CameraJumper.TryJumpAndSelect(pawn);
                TooltipHandler.TipRegion(title, "SCACenterPawn".Translate());
                panel.Draw(new Rect(0f, HeaderHeight, area.width, area.height - HeaderHeight));
                return;
            }

            string idle = pawn == null ? "SCASelectPawn".Translate()
                : pawn.Dead ? "SCAPawnDied".Translate() : "SCAPawnLeft".Translate();
            using (new TextBlock(GameFont.Small, TextAnchor.UpperLeft, true, Skin.Soft))
                Widgets.Label(new Rect(14f, HeaderHeight + 12f, area.width - 96f, IdleHeight - 20f), idle);
            DrawToggle(new Rect(area.width - 72f, HeaderHeight + 12f, 58f, 26f));
        }
    }
}
