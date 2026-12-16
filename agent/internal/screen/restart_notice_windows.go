//go:build windows

package screen

import (
	"context"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"runtime"
	"strconv"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"

	"github.com/404-developer-AI/Fleeto/agent/internal/restartnotice"
)

// The restart notice on Windows (PATCHING.md section 17): the card of the consent prompt (consent_window_windows.go), plain Win32 and GDI,
// started by the agent service as the user signed in on each Windows session, on its default desktop. The dropdown is drawn by the card
// itself in the style of Fleeto, never a control of Windows, and its list stays inside the card, which grows while it is open. The
// behaviour is restartnotice.Model, the layout restartnotice.LayoutCard; every text is drawn as plain text (DT_NOPREFIX).

var (
	procGetKeyState    = user32.NewProc("GetKeyState")
	procSetWindowTextW = user32.NewProc("SetWindowTextW")
)

const (
	wmSysKeyDown = 0x0104
	vkShiftKey   = 0x10
	vkUp         = 0x26
	vkDown       = 0x28

	noticeTimer = 8
	// wmNoticeState and wmNoticeEnd are posted by the readers: a new state from the agent, or the agent closed the card.
	wmNoticeState = wmApp + 21
	wmNoticeEnd   = wmApp + 22

	swpNoZOrder = 0x0004
)

// OpenRestartNotice starts the card on a Windows session as the user signed in there.
func OpenRestartNotice(_ context.Context, session string) (restartnotice.Card, error) {
	id, err := strconv.ParseUint(session, 10, 32)
	if err != nil {
		return nil, fmt.Errorf("the session %q is not a Windows session", session)
	}
	h, err := spawnAsSessionUser(consentLog(), uint32(id), restartnotice.Command, "restart notice")
	if err != nil {
		return nil, err
	}
	return helperCard(h), nil
}

// RestartNoticeTargets is every active session with a signed-in user: console and RDP.
func RestartNoticeTargets(sessions []string) []string { return sessions }

// RunRestartNotice shows the card of this Windows session until the agent closes it.
func RunRestartNotice(ctx context.Context, in io.Reader, out io.Writer, logger *slog.Logger) error {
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
			if w := activeNotice.Load(); w != nil {
				procPostMessageW.Call(w.hwnd, wmNoticeState, 0, 0)
			}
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
	if err := showNoticeWindow(ctx, first, states, ended, cardAnswers{out}); err != nil {
		logger.Warn("the restart notice could not be shown", "error", err)
		return err
	}
	return nil
}

// noticeWindow is the one card of this process; it is used on the window's thread only, except hwnd, which the readers post to.
type noticeWindow struct {
	hwnd    uintptr
	model   *restartnotice.Model
	layout  restartnotice.Layout
	dpi     int32
	fonts   struct{ brand, title, body, small, button, item, close uintptr }
	states  chan restartnotice.State
	answers cardAnswers
	pressed restartnotice.Part
}

var (
	activeNotice     atomic.Pointer[noticeWindow]
	noticeProcOnce   sync.Once
	noticeWindowProc uintptr
)

func showNoticeWindow(ctx context.Context, first restartnotice.State, states chan restartnotice.State, ended <-chan struct{}, answers cardAnswers) error {
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()

	if procSetProcessDpiAwarenessContext.Find() != nil {
		procSetProcessDPIAware.Call()
	} else if ok, _, _ := procSetProcessDpiAwarenessContext.Call(dpiPerMonitorAwareV2); ok == 0 {
		procSetProcessDPIAware.Call()
	}
	dpi := int32(96)
	if procGetDpiForSystem.Find() == nil {
		if v, _, _ := procGetDpiForSystem.Call(); v != 0 {
			dpi = int32(v)
		}
	}
	w := &noticeWindow{model: restartnotice.NewModel(first), dpi: dpi, states: states, answers: answers, pressed: restartnotice.PartNone}
	face, _ := windows.UTF16PtrFromString("Segoe UI")
	font := func(px, weight int32) uintptr {
		f, _, _ := procCreateFontW.Call(uintptr(-w.scale(px)), 0, 0, 0, uintptr(weight), 0, 0, 0, 1, 0, 0, 5, 0, uintptr(unsafe.Pointer(face)))
		return f
	}
	w.fonts.brand = font(12, fwSemiBold)
	w.fonts.title = font(19, fwSemiBold)
	w.fonts.body = font(14, fwNormal)
	w.fonts.small = font(12, fwNormal)
	w.fonts.button = font(14, fwSemiBold)
	w.fonts.item = font(14, fwNormal)
	w.fonts.close = font(18, fwNormal)
	defer func() {
		for _, f := range []uintptr{w.fonts.brand, w.fonts.title, w.fonts.body, w.fonts.small, w.fonts.button, w.fonts.item, w.fonts.close} {
			if f != 0 {
				procDeleteObject.Call(f)
			}
		}
	}()
	w.relayout()

	noticeProcOnce.Do(func() { noticeWindowProc = windows.NewCallback(noticeWndProc) })
	instance, _, _ := procGetModuleHandleW.Call(0)
	className, _ := windows.UTF16PtrFromString("FleetoRestartNotice")
	cursor, _, _ := procLoadCursorW.Call(0, idcArrow)
	class := wndClassEx{Style: csDropShadow | csHRedraw | csVRedraw, WndProc: noticeWindowProc, Instance: instance, ClassName: className,
		Cursor: cursor}
	class.Size = uint32(unsafe.Sizeof(class))
	procRegisterClassExW.Call(uintptr(unsafe.Pointer(&class)))

	screenW, screenH := systemMetric(smCXScreen), systemMetric(smCYScreen)
	x, y := max((screenW-w.layout.W)/2, 0), max((screenH-w.layout.H)/2, 0)
	title, _ := windows.UTF16PtrFromString(first.Texts.Title)
	hwnd, _, err := procCreateWindowExW.Call(wsExTopmost|wsExAppWindow, uintptr(unsafe.Pointer(className)), uintptr(unsafe.Pointer(title)),
		wsPopup, uintptr(x), uintptr(y), uintptr(w.layout.W), uintptr(w.layout.H), 0, 0, instance, 0)
	if hwnd == 0 {
		return fmtCallError("CreateWindowEx", err)
	}
	w.hwnd = hwnd
	activeNotice.Store(w)
	defer activeNotice.Store(nil)
	if procDwmSetWindowAttribute.Find() == nil {
		corner := uint32(dwmCornerRound)
		procDwmSetWindowAttribute.Call(hwnd, dwmaWindowCornerPreference, uintptr(unsafe.Pointer(&corner)), 4)
	}
	procShowWindow.Call(hwnd, swShow)
	procSetForegroundWindow.Call(hwnd)
	procSetTimer.Call(hwnd, noticeTimer, 250, 0)

	go func() {
		select {
		case <-ended:
		case <-ctx.Done():
		}
		procPostMessageW.Call(hwnd, wmNoticeEnd, 0, 0)
	}()

	var m winMsg
	for {
		r, _, _ := procGetMessageW.Call(uintptr(unsafe.Pointer(&m)), 0, 0, 0)
		if int32(r) <= 0 {
			break
		}
		procTranslateMessage.Call(uintptr(unsafe.Pointer(&m)))
		procDispatchMessageW.Call(uintptr(unsafe.Pointer(&m)))
	}
	return nil
}

func (w *noticeWindow) scale(v int32) int32 { return v * w.dpi / 96 }

// relayout measures the texts and places the parts for the model as it stands.
func (w *noticeWindow) relayout() {
	scale := func(v int) int { return int(w.scale(int32(v))) }
	texts := w.model.State.Texts
	choiceW := 0
	for _, c := range restartnotice.Choices {
		choiceW = max(choiceW, int(w.measureLine(w.fonts.item, restartnotice.ChoiceLabel(c))))
	}
	w.layout = restartnotice.LayoutCard(w.model, restartnotice.Measures{
		Scale:         scale,
		MessageHeight: int(w.measure(w.fonts.body, texts.Message, int32(restartnotice.InnerWidth(scale)))),
		ChoiceWidth:   choiceW,
		PostponeWidth: int(w.measureLine(w.fonts.button, texts.Postpone)),
		NowWidth:      int(w.measureLine(w.fonts.button, texts.Now)),
		OKWidth:       int(w.measureLine(w.fonts.button, restartnotice.OK)),
	})
}

func (w *noticeWindow) measure(font uintptr, text string, width int32) int32 {
	r := rect{0, 0, width, 0}
	calcText(font, text, &r, dtWordBreak|dtNoPrefix|dtEditControl)
	return r.Bottom - r.Top
}

func (w *noticeWindow) measureLine(font uintptr, text string) int32 {
	r := rect{}
	calcText(font, text, &r, dtSingleLine|dtNoPrefix)
	return r.Right - r.Left
}

func calcText(font uintptr, text string, r *rect, flags uintptr) {
	dc, _, _ := procGetDC.Call(0)
	if dc == 0 {
		return
	}
	defer procReleaseDC.Call(0, dc)
	old, _, _ := procSelectObject.Call(dc, font)
	defer procSelectObject.Call(dc, old)
	textUTF16, err := windows.UTF16FromString(text)
	if err != nil || len(textUTF16) < 2 {
		return
	}
	procDrawTextW.Call(dc, uintptr(unsafe.Pointer(&textUTF16[0])), uintptr(len(textUTF16)-1), uintptr(unsafe.Pointer(r)), flags|dtCalcRect)
}

// apply carries out what the model decided.
func (w *noticeWindow) apply(action restartnotice.Action) {
	switch action {
	case restartnotice.ActionRedraw:
		procInvalidateRect.Call(w.hwnd, 0, 0)
	case restartnotice.ActionResize:
		w.resize()
	case restartnotice.ActionPostpone:
		w.answers.send(w.model.PostponeAnswer())
	case restartnotice.ActionRestartNow:
		w.answers.send(w.model.RestartNowAnswer())
	case restartnotice.ActionHide:
		procShowWindow.Call(w.hwnd, swHide)
	case restartnotice.ActionShow:
		w.resize()
		procShowWindow.Call(w.hwnd, swShowNoActivate)
		procSetWindowPos.Call(w.hwnd, hwndTopmost, 0, 0, 0, 0, swpNoMove|swpNoSize|swpNoActivate)
	}
}

// resize lays the card out again and keeps its top left corner where it is.
func (w *noticeWindow) resize() {
	w.relayout()
	procSetWindowPos.Call(w.hwnd, 0, 0, 0, uintptr(w.layout.W), uintptr(w.layout.H), swpNoMove|swpNoZOrder|swpNoActivate)
	procInvalidateRect.Call(w.hwnd, 0, 0)
}

func keyOf(vk uintptr) (restartnotice.Key, bool) {
	switch vk {
	case vkReturn:
		return restartnotice.KeyEnter, true
	case vkEscape:
		return restartnotice.KeyEscape, true
	case vkTab:
		if s, _, _ := procGetKeyState.Call(vkShiftKey); int16(s) < 0 {
			return restartnotice.KeyShiftTab, true
		}
		return restartnotice.KeyTab, true
	case vkUp:
		return restartnotice.KeyUp, true
	case vkDown:
		return restartnotice.KeyDown, true
	case vkLeft:
		return restartnotice.KeyLeft, true
	case vkRight:
		return restartnotice.KeyRight, true
	}
	return 0, false
}

// noticeWndProc serves the card. A panic here would unwind into Windows: the card closes instead; the timer is the agent's.
func noticeWndProc(hwnd, message, wParam, lParam uintptr) (result uintptr) {
	w := activeNotice.Load()
	defer func() {
		if r := recover(); r != nil {
			result = 0
			procDestroyWindow.Call(hwnd)
		}
	}()
	if w == nil || hwnd != w.hwnd {
		r, _, _ := procDefWindowProcW.Call(hwnd, message, wParam, lParam)
		return r
	}
	x, y := int(int16(lParam&0xFFFF)), int(int16((lParam>>16)&0xFFFF))
	switch message {
	case wmEraseBkgnd:
		return 1
	case wmPaint:
		w.paint(hwnd)
		return 0
	case wmNoticeState:
		select {
		case s := <-w.states:
			title, _ := windows.UTF16PtrFromString(s.Texts.Title)
			procSetWindowTextW.Call(hwnd, uintptr(unsafe.Pointer(title)))
			w.model.SetState(s)
			w.resize()
		default:
		}
		return 0
	case wmNoticeEnd:
		procKillTimer.Call(hwnd, noticeTimer)
		procDestroyWindow.Call(hwnd)
		return 0
	case wmTimer:
		if wParam == noticeTimer {
			w.apply(w.model.Tick(time.Now()))
			if !w.model.Hidden {
				// In the last minutes the card stays on top of windows raised later, without taking the focus, as the consent prompt does.
				if w.model.KeepOnTop(time.Now()) {
					procSetWindowPos.Call(hwnd, hwndTopmost, 0, 0, 0, 0, swpNoMove|swpNoSize|swpNoActivate)
				}
				procInvalidateRect.Call(hwnd, 0, 0)
			}
		}
		return 0
	case wmSetCursor:
		if lParam&0xFFFF == 1 && w.model.Hover != restartnotice.PartNone {
			hand, _, _ := procLoadCursorW.Call(0, idcHand)
			procSetCursor.Call(hand)
			return 1
		}
	case wmMouseMove:
		w.apply(w.model.Move(w.layout.Hit(x, y)))
		return 0
	case wmLButtonDown:
		w.pressed = w.layout.Hit(x, y)
		return 0
	case wmLButtonUp:
		if part := w.layout.Hit(x, y); part == w.pressed {
			w.apply(w.model.Click(part))
		}
		w.pressed = restartnotice.PartNone
		return 0
	case wmKeyDown:
		if key, ok := keyOf(wParam); ok {
			w.apply(w.model.Key(key))
		}
		return 0
	case wmSysKeyDown:
		if wParam == vkDown {
			w.apply(w.model.Key(restartnotice.KeyAltDown))
			return 0
		}
	case wmKeyUp:
		if wParam == vkSpace {
			w.apply(w.model.Key(restartnotice.KeySpace))
		}
		return 0
	case wmClose:
		// Alt+F4 hides the card like its close button; closing is never an answer.
		w.apply(w.model.Click(restartnotice.PartClose))
		return 0
	case wmDestroy:
		procPostQuitMessage.Call(0)
		return 0
	}
	r, _, _ := procDefWindowProcW.Call(hwnd, message, wParam, lParam)
	return r
}

func toRect(r restartnotice.Rect) rect {
	return rect{int32(r.Left), int32(r.Top), int32(r.Right), int32(r.Bottom)}
}

func (w *noticeWindow) paint(hwnd uintptr) {
	var ps paintStruct
	dc, _, _ := procBeginPaint.Call(hwnd, uintptr(unsafe.Pointer(&ps)))
	if dc == 0 {
		return
	}
	defer procEndPaint.Call(hwnd, uintptr(unsafe.Pointer(&ps)))
	l, m := w.layout, w.model
	width, height := int32(l.W), int32(l.H)
	mem, _, _ := procCreateCompatibleDC.Call(dc)
	if mem == 0 {
		return
	}
	defer procDeleteDC.Call(mem)
	bitmap, _, _ := procCreateCompatibleBitmap.Call(dc, uintptr(width), uintptr(height))
	if bitmap == 0 {
		return
	}
	defer procDeleteObject.Call(bitmap)
	oldBitmap, _, _ := procSelectObject.Call(mem, bitmap)
	defer procSelectObject.Call(mem, oldBitmap)
	procSetBkMode.Call(mem, transparent)
	radius := int32(l.Radius)
	single := uintptr(dtSingleLine | dtNoPrefix | dtVCenter)

	fillRect(mem, rect{0, 0, width, height}, rgbBorder)
	fillRect(mem, rect{1, 1, width - 1, height - 1}, rgbWhite)
	fillRect(mem, toRect(l.Accent), rgbTeal)
	if !l.Close.Empty() {
		if m.Hover == restartnotice.PartClose {
			roundRect(mem, toRect(l.Close), radius, rgbStoneHover, rgbStoneHover, 1)
		}
		r := toRect(l.Close)
		drawText(mem, w.fonts.close, rgbMuted, "×", &r, dtCenter|single)
	}

	r := toRect(l.Brand)
	drawText(mem, w.fonts.brand, rgbTeal, "FLEETO", &r, single)
	r = toRect(l.Title)
	drawText(mem, w.fonts.title, rgbInk, m.State.Texts.Title, &r, single|dtEndEllipsis)
	r = toRect(l.Message)
	drawText(mem, w.fonts.body, rgbBody, m.State.Texts.Message, &r, dtWordBreak|dtNoPrefix|dtEditControl)

	now := time.Now()
	remaining, total := m.State.Remaining(now)
	bar := toRect(l.Bar)
	barH := bar.Bottom - bar.Top
	roundRect(mem, bar, barH, rgbTealTint, rgbTealTint, 1)
	if fill := int32(float64(bar.Right-bar.Left) * min(float64(remaining)/float64(total), 1)); fill > barH {
		roundRect(mem, rect{bar.Left, bar.Top, bar.Left + fill, bar.Bottom}, barH, rgbTeal, rgbTeal, 1)
	}
	r = toRect(l.Countdown)
	drawText(mem, w.fonts.small, rgbMuted, m.State.Countdown(now), &r, single)

	ring := w.scale(3)
	focusRing := func(p restartnotice.Rect) {
		f := toRect(p)
		roundRect(mem, rect{f.Left - ring, f.Top - ring, f.Right + ring, f.Bottom + ring}, radius+ring, 0, rgbTeal, w.scale(2))
	}
	if m.CanPostpone() {
		r = toRect(l.Label)
		drawText(mem, w.fonts.small, rgbBody, restartnotice.PostponeFor, &r, single)
		if m.Focus == restartnotice.PartDropdown && !m.Open {
			focusRing(l.Dropdown)
		}
		fieldFill := uint32(rgbWhite)
		if m.Hover == restartnotice.PartDropdown {
			fieldFill = rgbStoneHover
		}
		fieldBorder := uint32(rgbBorderDeep)
		if m.Open {
			fieldBorder = rgbTeal
		}
		field := toRect(l.Dropdown)
		roundRect(mem, field, radius, fieldFill, fieldBorder, 1)
		text := rect{field.Left + w.scale(12), field.Top, field.Right - w.scale(30), field.Bottom}
		drawText(mem, w.fonts.item, rgbInk, restartnotice.ChoiceLabel(m.Selected), &text, single|dtEndEllipsis)
		arrow := rect{field.Right - w.scale(30), field.Top, field.Right - w.scale(8), field.Bottom}
		drawText(mem, w.fonts.item, rgbMuted, "▾", &arrow, dtCenter|single)

		if m.Focus == restartnotice.PartPostpone {
			focusRing(l.Postpone)
		}
		postponeFill := uint32(rgbTeal)
		if m.Hover == restartnotice.PartPostpone {
			postponeFill = rgbTealHover
		}
		roundRect(mem, toRect(l.Postpone), radius, postponeFill, postponeFill, 1)
		r = toRect(l.Postpone)
		drawText(mem, w.fonts.button, rgbWhite, m.State.Texts.Postpone, &r, dtCenter|single|dtEndEllipsis)
	}
	if m.State.RestartNow {
		if m.Focus == restartnotice.PartRestartNow {
			focusRing(l.RestartNow)
		}
		nowFill := uint32(rgbWhite)
		if m.Hover == restartnotice.PartRestartNow {
			nowFill = rgbStoneHover
		}
		roundRect(mem, toRect(l.RestartNow), radius, nowFill, rgbBorderDeep, 1)
		r = toRect(l.RestartNow)
		drawText(mem, w.fonts.button, rgbInk, m.State.Texts.Now, &r, dtCenter|single|dtEndEllipsis)
	}
	if !l.OK.Empty() {
		if m.Focus == restartnotice.PartOK {
			focusRing(l.OK)
		}
		okFill := uint32(rgbTeal)
		if m.Hover == restartnotice.PartOK {
			okFill = rgbTealHover
		}
		roundRect(mem, toRect(l.OK), radius, okFill, okFill, 1)
		r = toRect(l.OK)
		drawText(mem, w.fonts.button, rgbWhite, restartnotice.OK, &r, dtCenter|single|dtEndEllipsis)
	}
	if !l.Left.Empty() {
		r = toRect(l.Left)
		drawText(mem, w.fonts.small, rgbMuted, restartnotice.LeftLine(m.State.Left), &r, single)
	}
	if m.Open && !l.List.Empty() {
		roundRect(mem, toRect(l.List), radius, rgbWhite, rgbBorderDeep, 1)
		for i, item := range l.Items {
			ir := toRect(item)
			if i == m.Highlight {
				fillRect(mem, ir, rgbStoneHover)
			}
			color, font := uint32(rgbInk), w.fonts.item
			if m.State.Choices[i] == m.Selected {
				color, font = rgbTeal, w.fonts.button
			}
			text := rect{ir.Left + w.scale(12), ir.Top, ir.Right - w.scale(8), ir.Bottom}
			drawText(mem, font, color, restartnotice.ChoiceLabel(m.State.Choices[i]), &text, single)
		}
	}

	procBitBlt.Call(dc, 0, 0, uintptr(width), uintptr(height), mem, 0, 0, srcCopy)
}
