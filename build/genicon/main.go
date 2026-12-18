// genicon 生成 CampusNet 全部图标（纯 Go 矢量光栅化，零依赖，可复现）：
//
//	assets/icons/tray-{online,reconnecting,failed,idle}-{dark,light}.ico
//	    托盘：单色学士帽剪影（dark=深色任务栏用白字形 / light=浅色任务栏用黑字形）
//	    + 右下状态点（绿=在线 / 橙空心环=重连中 / 红=全败 / 灰=不在校园网·启动中）。
//	    systray 以 LR_DEFAULTSIZE 按 SM_CXICON 取图，故内嵌 16~64 七档。
//	assets/icons/{green,blue,yellow,red}.png
//	    Toast 通知徽章（128px）：天科蓝学士帽底 + 右下状态角标（✓ / ✓ / ! / ✗）。
//	assets/icons/app.ico
//	    应用图标（天科蓝 #005BAC 学士帽，≥48px 带信号弧，≤40px 简版；256 档存 PNG）。
//	cmd/campusnet/rsrc_windows_amd64.syso
//	    把 app.ico 编成 COFF .rsrc（RT_GROUP_ICON id=1），go build 自动链接进 exe；
//	    设置窗经 WindowOptions.IconId=1 复用同一资源。
//
// 设计稿（SVG 参考）在 assets/brand/；以本文件为准。
// 用法：go run ./build/genicon（在仓库根目录执行）
package main

import (
	"bytes"
	"encoding/binary"
	"fmt"
	"image"
	"image/color"
	"image/png"
	"math"
	"os"
	"path/filepath"
)

// ---- 颜色 -------------------------------------------------------------------

type rgba struct{ r, g, b, a float64 } // 非预乘，0..1

func hex(s string, a float64) rgba {
	var r, g, b int
	fmt.Sscanf(s, "#%02x%02x%02x", &r, &g, &b)
	return rgba{float64(r) / 255, float64(g) / 255, float64(b) / 255, a}
}

func lerp(a, b rgba, t float64) rgba {
	return rgba{a.r + (b.r-a.r)*t, a.g + (b.g-a.g)*t, a.b + (b.b-a.b)*t, a.a + (b.a-a.a)*t}
}

var (
	white   = hex("#ffffff", 1)
	gold    = hex("#ffc53d", 1)
	tust0   = hex("#2b8de2", 1)
	tust1   = hex("#005BAC", 1) // 天科蓝
	tust2   = hex("#00468a", 1)
	fgDark  = hex("#ffffff", 1) // 深色任务栏上的字形
	fgLight = hex("#1f1f1f", 1) // 浅色任务栏上的字形
)

// ---- 形状（覆盖判定） ---------------------------------------------------------

type pt struct{ x, y float64 }

type shape func(x, y float64) bool

func circle(cx, cy, r float64) shape {
	return func(x, y float64) bool { return (x-cx)*(x-cx)+(y-cy)*(y-cy) <= r*r }
}

func ellipse(cx, cy, rx, ry float64) shape {
	return func(x, y float64) bool {
		dx, dy := (x-cx)/rx, (y-cy)/ry
		return dx*dx+dy*dy <= 1
	}
}

func ring(cx, cy, rOut, rIn float64) shape {
	return diff(circle(cx, cy, rOut), circle(cx, cy, rIn))
}

// segment 圆头线段（宽 w）。
func segment(a, b pt, w float64) shape {
	return func(x, y float64) bool {
		dx, dy := b.x-a.x, b.y-a.y
		t := ((x-a.x)*dx + (y-a.y)*dy) / (dx*dx + dy*dy)
		t = math.Max(0, math.Min(1, t))
		px, py := a.x+t*dx-x, a.y+t*dy-y
		return px*px+py*py <= w*w/4
	}
}

// polyline 圆头圆角折线。
func polyline(w float64, ps ...pt) shape {
	var ss []shape
	for i := 0; i+1 < len(ps); i++ {
		ss = append(ss, segment(ps[i], ps[i+1], w))
	}
	return union(ss...)
}

// polygon 非零环绕填充。
func polygon(ps ...pt) shape {
	return func(x, y float64) bool {
		wn := 0
		for i := range ps {
			a, b := ps[i], ps[(i+1)%len(ps)]
			cross := (b.x-a.x)*(y-a.y) - (x-a.x)*(b.y-a.y)
			if a.y <= y {
				if b.y > y && cross > 0 {
					wn++
				}
			} else if b.y <= y && cross < 0 {
				wn--
			}
		}
		return wn != 0
	}
}

// strokedPolygon 填充 + 圆角描边（等价 SVG stroke-linejoin=round）。
func strokedPolygon(w float64, ps ...pt) shape {
	closed := append(append([]pt{}, ps...), ps[0])
	return union(polygon(ps...), polyline(w, closed...))
}

// quad 二次贝塞尔展平（不含起点）。
func quad(p0, c, p1 pt, n int) []pt {
	out := make([]pt, 0, n)
	for i := 1; i <= n; i++ {
		t := float64(i) / float64(n)
		u := 1 - t
		out = append(out, pt{u*u*p0.x + 2*u*t*c.x + t*t*p1.x, u*u*p0.y + 2*u*t*c.y + t*t*p1.y})
	}
	return out
}

// arcStroke 圆头弧线：圆心 (cx,cy)，以正上方为 0°，左右各展开 span 度。
func arcStroke(cx, cy, r, span, w float64) shape {
	a := span * math.Pi / 180
	p1 := pt{cx - r*math.Sin(a), cy - r*math.Cos(a)}
	p2 := pt{cx + r*math.Sin(a), cy - r*math.Cos(a)}
	band := func(x, y float64) bool {
		dx, dy := x-cx, y-cy
		d := math.Hypot(dx, dy)
		if math.Abs(d-r) > w/2 {
			return false
		}
		ang := math.Atan2(dx, -dy) // 正上方为 0，顺时针为正
		return math.Abs(ang) <= a
	}
	return union(band, circle(p1.x, p1.y, w/2), circle(p2.x, p2.y, w/2))
}

func roundRect(x0, y0, w, h, r float64) shape {
	return func(x, y float64) bool {
		qx := math.Abs(x-(x0+w/2)) - (w/2 - r)
		qy := math.Abs(y-(y0+h/2)) - (h/2 - r)
		ox, oy := math.Max(qx, 0), math.Max(qy, 0)
		return math.Hypot(ox, oy)+math.Min(math.Max(qx, qy), 0) <= r
	}
}

func union(ss ...shape) shape {
	return func(x, y float64) bool {
		for _, s := range ss {
			if s(x, y) {
				return true
			}
		}
		return false
	}
}

func diff(a, b shape) shape { return func(x, y float64) bool { return a(x, y) && !b(x, y) } }

// transform 组变换：用户坐标 = t + k·p。
func transform(s shape, k, tx, ty float64) shape {
	return func(x, y float64) bool { return s((x-tx)/k, (y-ty)/k) }
}

// ---- 图层与渲染 ---------------------------------------------------------------

type paint func(x, y float64) rgba

func solid(c rgba) paint { return func(float64, float64) rgba { return c } }

// linear 线性渐变：(x1,y1)→(x2,y2) 投影，stops 为 [位置, 颜色] 对。
func linear(x1, y1, x2, y2 float64, offs []float64, cols []rgba) paint {
	dx, dy := x2-x1, y2-y1
	l2 := dx*dx + dy*dy
	return func(x, y float64) rgba {
		t := ((x-x1)*dx + (y-y1)*dy) / l2
		if t <= offs[0] {
			return cols[0]
		}
		for i := 1; i < len(offs); i++ {
			if t <= offs[i] {
				return lerp(cols[i-1], cols[i], (t-offs[i-1])/(offs[i]-offs[i-1]))
			}
		}
		return cols[len(cols)-1]
	}
}

type layer struct {
	s  shape
	p  paint
	op float64
}

type scene struct {
	vb     float64 // 设计视框边长
	layers []layer
}

func (sc *scene) add(s shape, p paint, op float64) { sc.layers = append(sc.layers, layer{s, p, op}) }

// render 超采样光栅化 → 非预乘 NRGBA。
func (sc scene) render(size int) *image.NRGBA {
	ss := 8
	if size >= 128 {
		ss = 4
	}
	img := image.NewNRGBA(image.Rect(0, 0, size, size))
	scale := sc.vb / float64(size)
	n := float64(ss * ss)
	for py := 0; py < size; py++ {
		for px := 0; px < size; px++ {
			var ar, ag, ab, aa float64 // 预乘累加
			for sy := 0; sy < ss; sy++ {
				for sx := 0; sx < ss; sx++ {
					x := (float64(px) + (float64(sx)+0.5)/float64(ss)) * scale
					y := (float64(py) + (float64(sy)+0.5)/float64(ss)) * scale
					var r, g, b, a float64
					for _, l := range sc.layers {
						if !l.s(x, y) {
							continue
						}
						c := l.p(x, y)
						ca := c.a * l.op
						r = c.r*ca + r*(1-ca)
						g = c.g*ca + g*(1-ca)
						b = c.b*ca + b*(1-ca)
						a = ca + a*(1-ca)
					}
					ar, ag, ab, aa = ar+r, ag+g, ab+b, aa+a
				}
			}
			ar, ag, ab, aa = ar/n, ag/n, ab/n, aa/n
			if aa > 0 {
				ar, ag, ab = ar/aa, ag/aa, ab/aa
			}
			img.SetNRGBA(px, py, color.NRGBA{to8(ar), to8(ag), to8(ab), to8(aa)})
		}
	}
	return img
}

func to8(v float64) uint8 { return uint8(math.Round(math.Max(0, math.Min(1, v)) * 255)) }

// ---- 设计：应用图标（256 视框） ------------------------------------------------

func addTile(sc *scene, cut shape) {
	tile := roundRect(8, 8, 240, 240, 56)
	if cut != nil {
		tile = diff(tile, cut)
	}
	// SVG: x1=.15 y1=0 → x2=.85 y2=1（objectBoundingBox 8..248）
	sc.add(tile, linear(8+0.15*240, 8, 8+0.85*240, 248, []float64{0, 0.55, 1}, []rgba{tust0, tust1, tust2}), 1)
	sc.add(tile, linear(0, 8, 0, 248, []float64{0, 0.5}, []rgba{hex("#ffffff", 0.16), hex("#ffffff", 0)}), 1)
}

// addCap 学士帽，组变换 translate(128-128k, 124+dy-124k) scale(k)。
func addCap(sc *scene, dy, k float64, cut shape) {
	tx, ty := 128-128*k, 124+dy-124*k
	t := func(s shape) shape {
		s = transform(s, k, tx, ty)
		if cut != nil {
			s = diff(s, cut)
		}
		return s
	}
	tf := func(p paint) paint { return func(x, y float64) rgba { return p((x-tx)/k, (y-ty)/k) } }

	sc.add(t(ellipse(128, 190, 58, 9)), solid(hex("#00305f", 1)), 0.28) // 落影
	body := append([]pt{{80, 128}, {80, 168}}, quad(pt{80, 168}, pt{128, 194}, pt{176, 168}, 24)...)
	body = append(body, pt{176, 128})
	sc.add(t(polygon(body...)), tf(linear(0, 128, 0, 181, []float64{0, 1},
		[]rgba{hex("#b9d4f0", 1), hex("#e3eefa", 1)})), 1)
	sc.add(t(polygon(pt{36, 122}, pt{128, 154}, pt{220, 122}, pt{220, 128}, pt{128, 160}, pt{36, 128})),
		solid(hex("#c8ddf3", 1)), 1) // 帽檐厚度
	sc.add(t(strokedPolygon(5, pt{36, 122}, pt{128, 88}, pt{220, 122}, pt{128, 156})), solid(white), 1)
	sc.add(t(polyline(7, pt{128, 122}, pt{198, 136}, pt{198, 170})), solid(gold), 1) // 流苏绳
	tassel := []pt{{190, 166}, {206, 166}, {206, 188}}
	tassel = append(tassel, quad(pt{206, 188}, pt{206, 194}, pt{198, 197}, 8)...)
	tassel = append(tassel, quad(pt{198, 197}, pt{190, 194}, pt{190, 188}, 8)...)
	sc.add(t(polygon(tassel...)), solid(gold), 1)
	sc.add(t(circle(128, 122, 8.5)), solid(gold), 1)
}

func appBig() scene {
	sc := scene{vb: 256}
	addTile(&sc, nil)
	addCap(&sc, 14, 1, nil)
	sc.add(union(arcStroke(128, 104, 32, 42, 15), arcStroke(128, 104, 58, 42, 15)), solid(white), 1)
	return sc
}

func appSmall() scene {
	sc := scene{vb: 256}
	addTile(&sc, nil)
	addCap(&sc, -6, 1.12, nil)
	return sc
}

// ---- 设计：Toast 徽章（256 视框，按 128 输出） --------------------------------

func toast(badge rgba, glyph string) scene {
	sc := scene{vb: 256}
	cut := circle(200, 200, 58) // 角标外圈透明切口
	addTile(&sc, cut)
	addCap(&sc, -10, 1.0, cut)
	sc.add(circle(200, 200, 48), solid(badge), 1)
	var g shape
	switch glyph {
	case "check":
		g = polyline(13, pt{178, 201}, pt{194, 217}, pt{223, 186})
	case "bang":
		g = union(segment(pt{200, 174}, pt{200, 206}, 14), circle(200, 224, 8))
	case "cross":
		g = union(segment(pt{182, 182}, pt{218, 218}, 13), segment(pt{218, 182}, pt{182, 218}, 13))
	}
	sc.add(g, solid(white), 1)
	return sc
}

// ---- 设计：托盘（64 视框） ------------------------------------------------------

type trayState struct {
	name     string
	dot      rgba
	hollow   bool    // 空心环（重连中：不只靠颜色区分，照顾色弱）
	glyphOp  float64 // 字形不透明度（失败/离线时虚化）
}

var trayStates = []trayState{
	{"online", hex("#22c55e", 1), false, 1},
	{"reconnecting", hex("#f59e0b", 1), true, 1},
	{"failed", hex("#ef4444", 1), false, 0.45},
	{"idle", hex("#9ca3af", 1), false, 0.45}, // 不在校园网 / 启动中
}

func tray(st trayState, fg rgba) scene {
	sc := scene{vb: 64}
	top := []pt{{3, 27}, {31, 15}, {59, 27}, {31, 39}}
	body := append([]pt{{15, 30}, {15, 47}}, quad(pt{15, 47}, pt{31, 56}, pt{47, 47}, 16)...)
	body = append(body, pt{47, 30})
	glyph := union(
		strokedPolygon(2.5, top...),
		diff(polygon(body...), strokedPolygon(7, top...)), // 帽顶与帽身之间留缝
		polyline(4.5, pt{31, 27}, pt{8, 32}, pt{8, 46}),   // 左侧流苏
	)
	glyph = diff(glyph, circle(50, 50, 15)) // 给状态点让位
	sc.add(glyph, solid(fg), st.glyphOp)
	if st.hollow {
		sc.add(ring(50, 50, 10.5, 5.5), solid(st.dot), 1)
	} else {
		sc.add(circle(50, 50, 10.5), solid(st.dot), 1)
	}
	return sc
}

// ---- ICO 容器 ---------------------------------------------------------------

type icoImage struct {
	size int
	data []byte // DIB（BITMAPINFOHEADER+XOR+AND）或 PNG（256 档）
}

func icoImages(pick func(size int) scene, sizes []int) []icoImage {
	out := make([]icoImage, 0, len(sizes))
	for _, sz := range sizes {
		img := pick(sz).render(sz)
		if sz >= 256 {
			var buf bytes.Buffer
			png.Encode(&buf, img)
			out = append(out, icoImage{sz, buf.Bytes()})
		} else {
			out = append(out, icoImage{sz, dib(img)})
		}
	}
	return out
}

func dimByte(sz int) byte {
	if sz >= 256 {
		return 0
	}
	return byte(sz)
}

func buildICO(imgs []icoImage) []byte {
	var out bytes.Buffer
	binary.Write(&out, binary.LittleEndian, [3]uint16{0, 1, uint16(len(imgs))})
	off := uint32(6 + 16*len(imgs))
	for _, im := range imgs {
		out.Write([]byte{dimByte(im.size), dimByte(im.size), 0, 0})
		binary.Write(&out, binary.LittleEndian, [2]uint16{1, 32})
		binary.Write(&out, binary.LittleEndian, [2]uint32{uint32(len(im.data)), off})
		off += uint32(len(im.data))
	}
	for _, im := range imgs {
		out.Write(im.data)
	}
	return out.Bytes()
}

// dib 32bpp BGRA，自下而上，后附全 0 AND 掩码（透明度由 alpha 表达）。
func dib(img *image.NRGBA) []byte {
	size := img.Rect.Dx()
	maskRow := ((size + 31) / 32) * 4
	var out bytes.Buffer
	hdr := make([]byte, 40)
	binary.LittleEndian.PutUint32(hdr[0:], 40)
	binary.LittleEndian.PutUint32(hdr[4:], uint32(size))
	binary.LittleEndian.PutUint32(hdr[8:], uint32(size*2))
	binary.LittleEndian.PutUint16(hdr[12:], 1)
	binary.LittleEndian.PutUint16(hdr[14:], 32)
	out.Write(hdr)
	for y := size - 1; y >= 0; y-- {
		for x := 0; x < size; x++ {
			c := img.NRGBAAt(x, y)
			out.Write([]byte{c.B, c.G, c.R, c.A})
		}
	}
	out.Write(make([]byte, maskRow*size))
	return out.Bytes()
}

// ---- COFF .syso（RT_ICON ×N + RT_GROUP_ICON id=1） ------------------------------

func buildSyso(imgs []icoImage) []byte {
	const (
		rtIcon      = 3
		rtGroupIcon = 14
		lang        = 0x0409
	)
	n := len(imgs)
	// 组图标目录（GRPICONDIR）
	var grp bytes.Buffer
	binary.Write(&grp, binary.LittleEndian, [3]uint16{0, 1, uint16(n)})
	for i, im := range imgs {
		grp.Write([]byte{dimByte(im.size), dimByte(im.size), 0, 0})
		binary.Write(&grp, binary.LittleEndian, [2]uint16{1, 32})
		binary.Write(&grp, binary.LittleEndian, uint32(len(im.data)))
		binary.Write(&grp, binary.LittleEndian, uint16(i+1))
	}
	blobs := make([][]byte, 0, n+1)
	for _, im := range imgs {
		blobs = append(blobs, im.data)
	}
	blobs = append(blobs, grp.Bytes())

	// 布局：根目录 | 类型3目录 | 类型14目录 | 语言目录×(n+1) | 数据项×(n+1) | 数据
	dirSize := func(entries int) int { return 16 + 8*entries }
	offRoot := 0
	offT3 := offRoot + dirSize(2)
	offT14 := offT3 + dirSize(n)
	offLang := offT14 + dirSize(1)
	offData := offLang + (n+1)*dirSize(1)
	offBlob := offData + (n+1)*16
	sec := new(bytes.Buffer)
	dirHdr := func(ids int) { binary.Write(sec, binary.LittleEndian, [4]uint32{0, 0, 0, uint32(ids) << 16}) }
	entry := func(id uint32, off int, sub bool) {
		v := uint32(off)
		if sub {
			v |= 0x80000000
		}
		binary.Write(sec, binary.LittleEndian, [2]uint32{id, v})
	}
	dirHdr(2)
	entry(rtIcon, offT3, true)
	entry(rtGroupIcon, offT14, true)
	dirHdr(n)
	for i := 0; i < n; i++ {
		entry(uint32(i+1), offLang+i*dirSize(1), true)
	}
	dirHdr(1)
	entry(1, offLang+n*dirSize(1), true)
	for i := 0; i <= n; i++ {
		dirHdr(1)
		entry(lang, offData+i*16, false)
	}
	// 数据项（OffsetToData 为 RVA，靠 ADDR32NB 重定位到节内偏移）
	var relocs []uint32
	blobOff := offBlob
	for _, b := range blobs {
		relocs = append(relocs, uint32(sec.Len()))
		binary.Write(sec, binary.LittleEndian, [4]uint32{uint32(blobOff), uint32(len(b)), 0, 0})
		blobOff += (len(b) + 7) &^ 7
	}
	for _, b := range blobs {
		sec.Write(b)
		sec.Write(make([]byte, ((len(b)+7)&^7)-len(b)))
	}

	const fileHdr, secHdr = 20, 40
	rawPtr := fileHdr + secHdr
	relPtr := rawPtr + sec.Len()
	symPtr := relPtr + 10*len(relocs)
	out := new(bytes.Buffer)
	binary.Write(out, binary.LittleEndian, uint16(0x8664)) // AMD64
	binary.Write(out, binary.LittleEndian, uint16(1))
	binary.Write(out, binary.LittleEndian, uint32(0))
	binary.Write(out, binary.LittleEndian, uint32(symPtr))
	binary.Write(out, binary.LittleEndian, uint32(1))
	binary.Write(out, binary.LittleEndian, [2]uint16{0, 0})
	out.Write([]byte(".rsrc\x00\x00\x00"))
	binary.Write(out, binary.LittleEndian, [6]uint32{0, 0, uint32(sec.Len()), uint32(rawPtr), uint32(relPtr), 0})
	binary.Write(out, binary.LittleEndian, [2]uint16{uint16(len(relocs)), 0})
	binary.Write(out, binary.LittleEndian, uint32(0x40000040)) // INITIALIZED_DATA | MEM_READ
	out.Write(sec.Bytes())
	for _, r := range relocs {
		binary.Write(out, binary.LittleEndian, r)
		binary.Write(out, binary.LittleEndian, uint32(0))
		binary.Write(out, binary.LittleEndian, uint16(3)) // IMAGE_REL_AMD64_ADDR32NB
	}
	out.Write([]byte(".rsrc\x00\x00\x00"))
	binary.Write(out, binary.LittleEndian, uint32(0))
	binary.Write(out, binary.LittleEndian, int16(1))
	binary.Write(out, binary.LittleEndian, uint16(0))
	out.Write([]byte{3, 0}) // IMAGE_SYM_CLASS_STATIC, 无辅助符号
	binary.Write(out, binary.LittleEndian, uint32(4)) // 空字符串表
	return out.Bytes()
}

// ---- 主流程 -----------------------------------------------------------------

func write(path string, data []byte) {
	if err := os.WriteFile(path, data, 0o644); err != nil {
		fmt.Fprintln(os.Stderr, "写", path, "失败:", err)
		os.Exit(1)
	}
	fmt.Printf("生成 %-44s %7d B\n", filepath.ToSlash(path), len(data))
}

func main() {
	dir := filepath.Join("assets", "icons")
	traySizes := []int{16, 20, 24, 32, 40, 48, 64}
	for _, st := range trayStates {
		for _, th := range []struct {
			name string
			fg   rgba
		}{{"dark", fgDark}, {"light", fgLight}} {
			st, fg := st, th.fg
			imgs := icoImages(func(int) scene { return tray(st, fg) }, traySizes)
			write(filepath.Join(dir, "tray-"+st.name+"-"+th.name+".ico"), buildICO(imgs))
		}
	}

	for _, t := range []struct {
		name, glyph string
		c           rgba
	}{
		{"green", "check", hex("#22c55e", 1)},
		{"blue", "check", hex("#3b82f6", 1)},
		{"yellow", "bang", hex("#f59e0b", 1)},
		{"red", "cross", hex("#ef4444", 1)},
	} {
		var buf bytes.Buffer
		png.Encode(&buf, toast(t.c, t.glyph).render(128))
		write(filepath.Join(dir, t.name+".png"), buf.Bytes())
	}

	appImgs := icoImages(func(sz int) scene {
		if sz <= 40 {
			return appSmall()
		}
		return appBig()
	}, []int{16, 20, 24, 32, 40, 48, 64, 128, 256})
	write(filepath.Join(dir, "app.ico"), buildICO(appImgs))
	write(filepath.Join("cmd", "campusnet", "rsrc_windows_amd64.syso"), buildSyso(appImgs))
}
