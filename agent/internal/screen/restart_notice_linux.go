//go:build linux

package screen

import (
	"context"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"time"

	"github.com/jezek/xgb"
	"github.com/jezek/xgb/xproto"

	"github.com/404-developer-AI/Fleeto/agent/internal/restartnotice"
)

// The restart notice on X11 (PATCHING.md section 17): the card of the consent prompt (consent_linux.go), drawn with the core protocol and a
// core font, run by "fleeto-agent restart-notice" as the user of the session on the screen. The dropdown is drawn by the card itself and
// its list stays inside the card, which grows while it is open. Unlike the consent prompt the card never grabs the keyboard, because it can
// stand open for a long time: a click on the card gives it the keyboard.

// colorStone100 is the shade under the pointer.
var colorStone100 = [3]uint8{0xF5, 0xF5, 0xF4}

const (
	tabKeysym      = 0xFF09
	isoLeftTab     = 0xFE20
	leftKeysym     = 0xFF51
	upKeysym       = 0xFF52
	rightKeysym    = 0xFF53
	downKeysym     = 0xFF54
	spaceKeysym    = 0x20
	kpDownKeysym   = 0xFF99
	altModifier    = xproto.ModMask1
	shiftModifier  = xproto.ModMaskShift
	noticeEventMax = 32
)

// OpenRestartNotice starts the card on the screen of this endpoint as the user of its session; ErrNoDisplay when there is no X11 screen.
func OpenRestartNotice(ctx context.Context, _ string) (restartnotice.Card, error) {
	console, err := findConsole(ctx)
	if err != nil {
		return nil, fmt.Errorf("%w: %v", ErrNoDisplay, err)
	}
	uid, gid, err := sessionAccount(console.session)
	if err != nil {
		return nil, err
	}
	h, err := spawnX11Child(consentLog(), restartnotice.Command, "restart notice", console, uid, gid, []uint32{gid})
	if err != nil {
		return nil, err
	}
	return helperCard(h), nil
}

// RestartNoticeTargets is the screen of the endpoint: one card, whoever is signed in elsewhere (an SSH session has no screen).
func RestartNoticeTargets(sessions []string) []string {
	if len(sessions) == 0 {
		return nil
	}
	return []string{"console"}
}

// RunRestartNotice shows the card until the agent closes it.
func RunRestartNotice(ctx context.Context, in io.Reader, out io.Writer, logger *slog.Logger) error {
	conn, _, err := startX11Child(in)
	if err != nil {
		return err
	}
	defer conn.Close()
	states := make(chan restartnotice.State, 1)
	ended := make(chan struct{})
	go func() {
		defer close(ended)
		_ = restartnotice.ReadStates(in, func(s restartnotice.State) {
			select {
			case <-states:
			default:
			}
			states <- s
		})
	}()
	var first restartnotice.State
	select {
	case first = <-states:
	case <-ended:
		return errors.New("the agent closed the restart notice before it was shown")
	case <-ctx.Done():
		return ctx.Err()
	}
	if err := showNoticeX11(ctx, conn, first, states, ended, cardAnswers{out}); err != nil {
		logger.Warn("the restart notice could not be shown", "error", err)
		return err
	}
	return nil
}

func showNoticeX11(ctx context.Context, conn *xgb.Conn, first restartnotice.State, states <-chan restartnotice.State, ended <-chan struct{},
	answers cardAnswers) error {
	setup := xproto.Setup(conn)
	screen := setup.DefaultScreen(conn)
	ui, err := newXUI(conn, screen)
	if err != nil {
		return err
	}
	model := restartnotice.NewModel(first)
	measure := func() restartnotice.Layout {
		scale := func(v int) int { return v }
		choiceW := 0
		for _, c := range restartnotice.Choices {
			choiceW = max(choiceW, ui.width(restartnotice.ChoiceLabel(c)))
		}
		chars := max(restartnotice.InnerWidth(scale)/ui.charW, 20)
		lines := len(wrapText(model.State.Texts.Message, chars))
		return restartnotice.LayoutCard(model, restartnotice.Measures{Scale: scale, MessageHeight: lines * (ui.lineHeight() + 4),
			ChoiceWidth: choiceW, PostponeWidth: ui.width(model.State.Texts.Postpone), NowWidth: ui.width(model.State.Texts.Now),
			OKWidth: ui.width(restartnotice.OK)})
	}
	l := measure()
	area := primaryMonitorOf(conn, screen)
	x, y := area.X+(area.Width-l.W)/2, area.Y+(area.Height-l.H)/2

	white, ink, body, muted := ui.color(colorWhite), ui.color(colorStone900), ui.color(colorStone700), ui.color(colorStone500)
	border, teal, tint, hover := ui.color(colorStone300), ui.color(colorTeal), ui.color(colorTealTint), ui.color(colorStone100)
	win, err := ui.createPopup(x, y, l.W, l.H, white, xproto.EventMaskExposure|xproto.EventMaskButtonPress|xproto.EventMaskButtonRelease|
		xproto.EventMaskKeyPress|xproto.EventMaskPointerMotion)
	if err != nil {
		return err
	}
	defer xproto.DestroyWindow(conn, win)
	d := xproto.Drawable(win)
	inkGC, _ := ui.gc(d, ink, white)
	bodyGC, _ := ui.gc(d, body, white)
	mutedGC, _ := ui.gc(d, muted, white)
	tealText, _ := ui.gc(d, teal, white)
	onTeal, _ := ui.gc(d, white, teal)
	outline, _ := ui.gc(d, border, white)
	fill, _ := ui.gc(d, teal, white)
	track, _ := ui.gc(d, tint, white)
	shade, _ := ui.gc(d, hover, white)
	paper, _ := ui.gc(d, white, white)
	inkOnShade, _ := ui.gc(d, ink, hover)
	tealOnShade, _ := ui.gc(d, teal, hover)
	xproto.MapWindow(conn, win)
	ui.raise(win)

	rectOf := func(r restartnotice.Rect) xproto.Rectangle {
		return xproto.Rectangle{X: int16(r.Left), Y: int16(r.Top), Width: uint16(max(r.Right-r.Left, 0)), Height: uint16(max(r.Bottom-r.Top, 0))}
	}
	frame := func(gc xproto.Gcontext, r restartnotice.Rect) {
		xr := rectOf(r)
		xproto.PolyRectangle(conn, d, gc, []xproto.Rectangle{{X: xr.X, Y: xr.Y, Width: xr.Width - 1, Height: xr.Height - 1}})
	}
	baseline := func(r restartnotice.Rect) int { return r.Top + (r.Bottom-r.Top+ui.ascent-ui.descent)/2 }
	centered := func(gc xproto.Gcontext, r restartnotice.Rect, s string) {
		ui.text(d, gc, r.Left+(r.Right-r.Left-ui.width(s))/2, baseline(r), s)
	}
	draw := func() {
		if model.Hidden {
			return
		}
		xproto.ClearArea(conn, false, win, 0, 0, 0, 0)
		xproto.PolyRectangle(conn, d, outline, []xproto.Rectangle{{Width: uint16(l.W - 1), Height: uint16(l.H - 1)}})
		xproto.PolyFillRectangle(conn, d, fill, []xproto.Rectangle{rectOf(l.Accent)})
		if !l.Close.Empty() {
			gc := mutedGC
			if model.Hover == restartnotice.PartClose {
				xproto.PolyFillRectangle(conn, d, shade, []xproto.Rectangle{rectOf(l.Close)})
				gc = inkOnShade
			}
			centered(gc, l.Close, "x")
		}
		ui.text(d, tealText, l.Brand.Left, baseline(l.Brand), "FLEETO")
		ui.boldText(d, inkGC, l.Title.Left, baseline(l.Title), model.State.Texts.Title)
		chars := max(restartnotice.InnerWidth(func(v int) int { return v })/ui.charW, 20)
		for i, line := range wrapText(model.State.Texts.Message, chars) {
			ui.text(d, bodyGC, l.Message.Left, l.Message.Top+ui.ascent+i*(ui.lineHeight()+4), line)
		}
		now := time.Now()
		remaining, total := model.State.Remaining(now)
		bar := rectOf(l.Bar)
		xproto.PolyFillRectangle(conn, d, track, []xproto.Rectangle{bar})
		if filled := int(float64(bar.Width) * min(float64(remaining)/float64(total), 1)); filled > 0 {
			xproto.PolyFillRectangle(conn, d, fill, []xproto.Rectangle{{X: bar.X, Y: bar.Y, Width: uint16(filled), Height: bar.Height}})
		}
		ui.text(d, mutedGC, l.Countdown.Left, baseline(l.Countdown), model.State.Countdown(now))
		ring := func(r restartnotice.Rect) {
			frame(fill, restartnotice.Rect{Left: r.Left - 2, Top: r.Top - 2, Right: r.Right + 2, Bottom: r.Bottom + 2})
		}
		if model.CanPostpone() {
			ui.text(d, bodyGC, l.Label.Left, baseline(l.Label), restartnotice.PostponeFor)
			fieldText := inkGC
			if model.Hover == restartnotice.PartDropdown {
				xproto.PolyFillRectangle(conn, d, shade, []xproto.Rectangle{rectOf(l.Dropdown)})
				fieldText = inkOnShade
			}
			if model.Open {
				frame(fill, l.Dropdown)
			} else {
				frame(outline, l.Dropdown)
			}
			if model.Focus == restartnotice.PartDropdown && !model.Open {
				ring(l.Dropdown)
			}
			ui.text(d, fieldText, l.Dropdown.Left+10, baseline(l.Dropdown), restartnotice.ChoiceLabel(model.Selected))
			// The arrow of the field: a small triangle pointing down.
			ax, ay := l.Dropdown.Right-18, baseline(l.Dropdown)-ui.ascent/2
			xproto.FillPoly(conn, d, fill, xproto.PolyShapeConvex, xproto.CoordModeOrigin,
				[]xproto.Point{{X: int16(ax - 5), Y: int16(ay - 2)}, {X: int16(ax + 5), Y: int16(ay - 2)}, {X: int16(ax), Y: int16(ay + 4)}})

			xproto.PolyFillRectangle(conn, d, fill, []xproto.Rectangle{rectOf(l.Postpone)})
			if model.Focus == restartnotice.PartPostpone {
				ring(l.Postpone)
			}
			ui.boldText(d, onTeal, l.Postpone.Left+(l.Postpone.Right-l.Postpone.Left-ui.width(model.State.Texts.Postpone))/2,
				baseline(l.Postpone), model.State.Texts.Postpone)
		}
		if model.State.RestartNow {
			nowText := inkGC
			if model.Hover == restartnotice.PartRestartNow {
				xproto.PolyFillRectangle(conn, d, shade, []xproto.Rectangle{rectOf(l.RestartNow)})
				nowText = inkOnShade
			}
			frame(outline, l.RestartNow)
			if model.Focus == restartnotice.PartRestartNow {
				ring(l.RestartNow)
			}
			centered(nowText, l.RestartNow, model.State.Texts.Now)
		}
		if !l.OK.Empty() {
			xproto.PolyFillRectangle(conn, d, fill, []xproto.Rectangle{rectOf(l.OK)})
			if model.Focus == restartnotice.PartOK {
				ring(l.OK)
			}
			ui.boldText(d, onTeal, l.OK.Left+(l.OK.Right-l.OK.Left-ui.width(restartnotice.OK))/2, baseline(l.OK), restartnotice.OK)
		}
		if !l.Left.Empty() {
			ui.text(d, mutedGC, l.Left.Left, baseline(l.Left), restartnotice.LeftLine(model.State.Left))
		}
		if model.Open && !l.List.Empty() {
			xproto.PolyFillRectangle(conn, d, outline, []xproto.Rectangle{rectOf(l.List)})
			xproto.PolyFillRectangle(conn, d, paper, []xproto.Rectangle{rectOf(restartnotice.Rect{Left: l.List.Left + 1, Top: l.List.Top + 1,
				Right: l.List.Right - 1, Bottom: l.List.Bottom - 1})})
			for i, item := range l.Items {
				gc := inkGC
				if i == model.Highlight {
					xproto.PolyFillRectangle(conn, d, shade, []xproto.Rectangle{rectOf(item)})
					gc = inkOnShade
				}
				label := restartnotice.ChoiceLabel(model.State.Choices[i])
				if model.State.Choices[i] == model.Selected {
					gc = tealText
					if i == model.Highlight {
						gc = tealOnShade
					}
					ui.boldText(d, gc, item.Left+10, baseline(item), label)
					continue
				}
				ui.text(d, gc, item.Left+10, baseline(item), label)
			}
		}
	}
	relayout := func() {
		l = measure()
		xproto.ConfigureWindow(conn, win, xproto.ConfigWindowWidth|xproto.ConfigWindowHeight, []uint32{uint32(l.W), uint32(l.H)})
		draw()
	}
	apply := func(action restartnotice.Action) {
		switch action {
		case restartnotice.ActionRedraw:
			draw()
		case restartnotice.ActionResize:
			relayout()
		case restartnotice.ActionPostpone:
			answers.send(model.PostponeAnswer())
		case restartnotice.ActionRestartNow:
			answers.send(model.RestartNowAnswer())
		case restartnotice.ActionHide:
			xproto.UnmapWindow(conn, win)
		case restartnotice.ActionShow:
			xproto.MapWindow(conn, win)
			ui.raise(win)
			relayout()
		}
	}

	events := make(chan xgb.Event, noticeEventMax)
	go func() {
		for {
			ev, xerr := conn.WaitForEvent()
			if ev == nil && xerr == nil {
				close(events)
				return
			}
			if ev != nil {
				select {
				case events <- ev:
				default:
				}
			}
		}
	}()
	keymap := consentKeymap(conn, setup)
	tick := time.NewTicker(time.Second)
	defer tick.Stop()
	pressed := restartnotice.PartNone
	for {
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-ended:
			return nil
		case s := <-states:
			model.SetState(s)
			relayout()
		case <-tick.C:
			apply(model.Tick(time.Now()))
			if model.KeepOnTop(time.Now()) {
				ui.raise(win)
			}
			draw()
		case ev, ok := <-events:
			if !ok {
				return errors.New("the X display closed")
			}
			switch e := ev.(type) {
			case xproto.ExposeEvent:
				if e.Count == 0 {
					draw()
				}
			case xproto.MotionNotifyEvent:
				apply(model.Move(l.Hit(int(e.EventX), int(e.EventY))))
			case xproto.ButtonPressEvent:
				if e.Detail == xproto.ButtonIndex1 {
					// A click gives the card the keyboard; it never grabs it.
					xproto.SetInputFocus(conn, xproto.InputFocusParent, win, xproto.TimeCurrentTime)
					pressed = l.Hit(int(e.EventX), int(e.EventY))
				}
			case xproto.ButtonReleaseEvent:
				if e.Detail == xproto.ButtonIndex1 {
					if part := l.Hit(int(e.EventX), int(e.EventY)); part == pressed {
						apply(model.Click(part))
					}
					pressed = restartnotice.PartNone
				}
			case xproto.KeyPressEvent:
				if key, ok := noticeKey(keymap[e.Detail], e.State); ok {
					apply(model.Key(key))
				}
			}
		}
	}
}

func noticeKey(keysym uint32, state uint16) (restartnotice.Key, bool) {
	switch keysym {
	case returnKeysym, kpEnterKeysym:
		return restartnotice.KeyEnter, true
	case escapeKeysym:
		return restartnotice.KeyEscape, true
	case spaceKeysym:
		return restartnotice.KeySpace, true
	case isoLeftTab:
		return restartnotice.KeyShiftTab, true
	case tabKeysym:
		if state&shiftModifier != 0 {
			return restartnotice.KeyShiftTab, true
		}
		return restartnotice.KeyTab, true
	case upKeysym:
		return restartnotice.KeyUp, true
	case downKeysym, kpDownKeysym:
		if state&altModifier != 0 {
			return restartnotice.KeyAltDown, true
		}
		return restartnotice.KeyDown, true
	case leftKeysym:
		return restartnotice.KeyLeft, true
	case rightKeysym:
		return restartnotice.KeyRight, true
	}
	return 0, false
}
