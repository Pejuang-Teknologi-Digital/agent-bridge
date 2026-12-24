package tray

import (
	"bytes"
	"encoding/binary"
	"image"
	"image/color"
	"image/png"
	"math"
)

// Icons are drawn at start: no asset files. A rounded phone with a link dot.

func drawIcon(size int, body, mark color.NRGBA, badge bool) []byte {
	img := image.NewNRGBA(image.Rect(0, 0, size, size))
	s := float64(size)
	// Phone outline: rounded rect
	x0, y0, x1, y1 := s*0.28, s*0.08, s*0.72, s*0.92
	r := s * 0.10
	stroke := s * 0.09
	for y := 0; y < size; y++ {
		for x := 0; x < size; x++ {
			px, py := float64(x)+0.5, float64(y)+0.5
			d := roundRectDist(px, py, x0, y0, x1, y1, r)
			a := 0.0
			if d < 0 && d > -stroke {
				a = 1
			} else if d >= 0 && d < 1 {
				a = 1 - d
			} else if d <= -stroke && d > -stroke-1 {
				a = d + stroke + 1
			}
			// Screen dot (the "agent")
			cd := math.Hypot(px-s*0.5, py-s*0.5) - s*0.11
			if cd < 1 {
				a = math.Max(a, math.Min(1, 1-cd))
			}
			if a > 0 {
				img.SetNRGBA(x, y, color.NRGBA{body.R, body.G, body.B, uint8(float64(body.A) * math.Min(a, 1))})
			}
			if badge {
				bd := math.Hypot(px-s*0.78, py-s*0.22) - s*0.2
				if bd < 1 {
					ba := math.Min(1, 1-bd)
					img.SetNRGBA(x, y, color.NRGBA{mark.R, mark.G, mark.B, uint8(255 * ba)})
				}
			}
		}
	}
	var b bytes.Buffer
	png.Encode(&b, img)
	return b.Bytes()
}

func roundRectDist(px, py, x0, y0, x1, y1, r float64) float64 {
	cx, cy := (x0+x1)/2, (y0+y1)/2
	hx, hy := (x1-x0)/2-r, (y1-y0)/2-r
	dx, dy := math.Abs(px-cx)-hx, math.Abs(py-cy)-hy
	ox, oy := math.Max(dx, 0), math.Max(dy, 0)
	return math.Hypot(ox, oy) + math.Min(math.Max(dx, dy), 0) - r
}

// toICO wraps a PNG in an .ico container (Vista+ reads PNG entries).
func toICO(pngData []byte, size int) []byte {
	var b bytes.Buffer
	binary.Write(&b, binary.LittleEndian, []uint16{0, 1, 1})
	dim := byte(size)
	if size >= 256 {
		dim = 0
	}
	b.Write([]byte{dim, dim, 0, 0})
	binary.Write(&b, binary.LittleEndian, []uint16{1, 32})
	binary.Write(&b, binary.LittleEndian, []uint32{uint32(len(pngData)), 22})
	b.Write(pngData)
	return b.Bytes()
}
