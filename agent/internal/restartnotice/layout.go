package restartnotice

// The layout of the card: a pure function of the scale and the measured texts, the same on Windows (pixels at the DPI of the window) and
// Linux (pixels of a core font), tested without a screen. The list of the dropdown is drawn inside the card, never as a window of its own:
// when it opens below the field the card grows as far as needed.

// Rect is a rectangle in pixels of the card; Right and Bottom are outside it.
type Rect struct{ Left, Top, Right, Bottom int }

// Contains reports whether a point is inside.
func (r Rect) Contains(x, y int) bool {
	return x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom
}

// Empty reports whether the rectangle holds nothing.
func (r Rect) Empty() bool { return r.Right <= r.Left || r.Bottom <= r.Top }

// Measures are what the platform measured for the layout.
type Measures struct {
	// Scale turns a size at 96 DPI into pixels.
	Scale func(int) int
	// MessageHeight is the height of the wrapped message at the inner width of the narrowest card.
	MessageHeight int
	// ChoiceWidth is the width of the longest duration of the dropdown; PostponeWidth and NowWidth of the two labels.
	ChoiceWidth, PostponeWidth, NowWidth int
	// OKWidth is the width of the label of the OK button of a warning.
	OKWidth int
}

// Layout is where the parts stand.
type Layout struct {
	W, H, Radius                          int
	Accent, Close                         Rect
	Brand, Title, Message, Bar, Countdown Rect
	Label, Dropdown, Postpone, RestartNow Rect
	OK                                    Rect
	Left                                  Rect
	List                                  Rect
	Items                                 []Rect
}

// Width is the width of the narrowest card, for measuring the message.
func Width(scale func(int) int) int { return scale(460) }

// InnerWidth is the width of the text of the narrowest card.
func InnerWidth(scale func(int) int) int { return scale(460) - 2*scale(28) }

// LayoutCard places the parts for a model. Parts the model does not show stay empty.
func LayoutCard(m *Model, ms Measures) Layout {
	s := ms.Scale
	pad := s(28)
	l := Layout{W: s(460), Radius: s(8)}
	postponing := m.State.Postponing
	canPostpone := m.CanPostpone()

	buttonH := s(36)
	dropdownW := max(s(150), ms.ChoiceWidth+s(48))
	postponeW := max(s(104), ms.PostponeWidth+s(40))
	nowW := max(s(120), ms.NowWidth+s(40))
	okW := max(s(104), ms.OKWidth+s(40))
	warning := m.State.Warning
	row := 0
	if canPostpone {
		row = dropdownW + s(10) + postponeW
	}
	if m.State.RestartNow {
		if row > 0 {
			row += s(16)
		}
		row += nowW
	}
	if warning {
		row = okW
	}
	// A long label of the policy widens the card rather than cutting a button.
	l.W = max(l.W, row+2*pad)
	inner := l.W - 2*pad

	l.Accent = Rect{0, 0, l.W, s(6)}
	if m.State.Hideable() {
		l.Close = Rect{l.W - s(12) - s(28), s(14), l.W - s(12), s(14) + s(28)}
	}
	y := l.Accent.Bottom + s(22)
	l.Brand = Rect{pad, y, pad + inner - s(32), y + s(16)}
	y = l.Brand.Bottom + s(6)
	l.Title = Rect{pad, y, pad + inner, y + s(26)}
	y = l.Title.Bottom + s(10)
	l.Message = Rect{pad, y, pad + inner, y + max(ms.MessageHeight, s(20))}
	y = l.Message.Bottom + s(20)
	l.Bar = Rect{pad, y, pad + inner, y + s(6)}
	y = l.Bar.Bottom + s(8)
	l.Countdown = Rect{pad, y, pad + inner, y + s(18)}
	y = l.Countdown.Bottom + s(22)
	if canPostpone {
		l.Label = Rect{pad, y, pad + dropdownW, y + s(18)}
		y = l.Label.Bottom + s(6)
		l.Dropdown = Rect{pad, y, pad + dropdownW, y + buttonH}
		l.Postpone = Rect{l.Dropdown.Right + s(10), y, l.Dropdown.Right + s(10) + postponeW, y + buttonH}
	}
	if m.State.RestartNow {
		l.RestartNow = Rect{l.W - pad - nowW, y, l.W - pad, y + buttonH}
	}
	if warning {
		l.OK = Rect{l.W - pad - okW, y, l.W - pad, y + buttonH}
	}
	bottom := y
	if canPostpone || m.State.RestartNow || warning {
		bottom = y + buttonH
	}
	if postponing {
		l.Left = Rect{pad, bottom + s(14), pad + inner, bottom + s(14) + s(18)}
		bottom = l.Left.Bottom
	}
	l.H = bottom + pad
	if m.Open && canPostpone {
		itemH := s(30)
		top := l.Dropdown.Bottom + s(4)
		l.List = Rect{l.Dropdown.Left, top, l.Dropdown.Right, top + s(4) + len(m.State.Choices)*itemH + s(4)}
		for i := range m.State.Choices {
			t := top + s(4) + i*itemH
			l.Items = append(l.Items, Rect{l.List.Left + s(1), t, l.List.Right - s(1), t + itemH})
		}
		l.H = max(l.H, l.List.Bottom+pad)
	}
	return l
}

// Hit is the part under a point: the items of the open list above everything else.
func (l Layout) Hit(x, y int) Part {
	for i, item := range l.Items {
		if item.Contains(x, y) {
			return PartItem + Part(i)
		}
	}
	if !l.List.Empty() && l.List.Contains(x, y) {
		return PartNone
	}
	for _, p := range []struct {
		part Part
		r    Rect
	}{{PartClose, l.Close}, {PartDropdown, l.Dropdown}, {PartPostpone, l.Postpone}, {PartRestartNow, l.RestartNow}, {PartOK, l.OK}} {
		if !p.r.Empty() && p.r.Contains(x, y) {
			return p.part
		}
	}
	return PartNone
}
