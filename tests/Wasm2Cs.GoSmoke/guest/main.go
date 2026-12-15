// A Go program for scripts/go-smoke.sh: built with GOOS=wasip1, translated by wasm2cs and run,
// its output must equal the same program's run as native Go. With "bench" it times each workload.
package main

import (
	"bytes"
	"compress/flate"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"math/big"
	"math/rand"
	"os"
	"reflect"
	"regexp"
	"sort"
	"strings"
	"sync"
	"time"
)

type rec struct {
	ID    int               `json:"id"`
	Name  string            `json:"name"`
	Tags  []string          `json:"tags"`
	Score float64           `json:"score"`
	Attrs map[string]string `json:"attrs"`
}

var (
	data []byte
	recs []rec
)

func shaWork() string {
	s := sha256.Sum256(data)
	return fmt.Sprintf("%x", s)
}

func sortWork() string {
	r := rand.New(rand.NewSource(2))
	a := make([]int, 300000)
	for i := range a {
		a[i] = r.Int()
	}
	sort.Ints(a)
	h := uint64(0)
	for i, v := range a {
		if i > 0 && a[i-1] > v {
			return "unsorted"
		}
		h = h*31 + uint64(v)
	}
	return fmt.Sprintf("%d %d %x", a[0], a[len(a)-1], h)
}

func jsonWork() string {
	b, err := json.Marshal(recs)
	if err != nil {
		return err.Error()
	}
	var back []rec
	if err := json.Unmarshal(b, &back); err != nil {
		return err.Error()
	}
	return fmt.Sprintf("%d %x %v", len(b), sha256.Sum256(b), reflect.DeepEqual(recs, back))
}

func flateWork() string {
	var buf bytes.Buffer
	w, _ := flate.NewWriter(&buf, 6)
	w.Write(data[:1<<20])
	w.Close()
	n := buf.Len()
	out, err := io.ReadAll(flate.NewReader(&buf))
	if err != nil {
		return err.Error()
	}
	return fmt.Sprintf("%d %v", n, bytes.Equal(out, data[:1<<20]))
}

func mapWork() string {
	m := map[int]int{}
	for i := 0; i < 400000; i++ {
		m[i*7919%1000003] += i
	}
	sum := 0
	for k, v := range m {
		sum += k ^ v
	}
	return fmt.Sprintf("%d %d", len(m), sum)
}

// Goroutines and channels: the scheduler switches stacks inside the module.
func goroutineWork() string {
	in, out := make(chan int), make(chan int)
	var wg sync.WaitGroup
	for w := 0; w < 8; w++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for v := range in {
				out <- v * v
			}
		}()
	}
	go func() {
		for i := 0; i < 10000; i++ {
			in <- i
		}
		close(in)
	}()
	go func() { wg.Wait(); close(out) }()
	sum := 0
	for v := range out {
		sum += v
	}
	return fmt.Sprint(sum)
}

// Deep recursion grows the goroutine stack (morestack copies it).
func depth(n int) int {
	var pad [64]byte
	pad[n%64] = byte(n)
	if n == 0 {
		return int(pad[0])
	}
	return depth(n-1) + int(pad[n%64]&1)
}

func panicWork() (s string) {
	defer func() {
		if r := recover(); r != nil {
			s = fmt.Sprint("recovered: ", r)
		}
	}()
	var a []int
	_ = a[len(os.Args)+5]
	return "no panic"
}

func bigWork() string {
	f := big.NewInt(1)
	for i := int64(2); i <= 300; i++ {
		f.Mul(f, big.NewInt(i))
	}
	s := f.String()
	return fmt.Sprintf("%d %s", len(s), s[:20])
}

func textWork() string {
	re := regexp.MustCompile(`name-(\d+)7\b`)
	var sb strings.Builder
	for _, r := range recs[:200] {
		sb.WriteString(r.Name)
		sb.WriteByte(' ')
	}
	ms := re.FindAllStringSubmatch(sb.String(), -1)
	return fmt.Sprintf("%d %v %v", len(ms), ms[0][1], errors.Is(fmt.Errorf("w: %w", io.EOF), io.EOF))
}

func main() {
	data = make([]byte, 4<<20)
	r := rand.New(rand.NewSource(1))
	for i := range data {
		data[i] = byte(r.Intn(16))
	}
	recs = make([]rec, 5000)
	for i := range recs {
		recs[i] = rec{ID: i, Name: fmt.Sprintf("name-%d", i), Tags: []string{"a", "bb", "ccc"}, Score: float64(i) / 7, Attrs: map[string]string{"k": "v", "x": strings.Repeat("y", i%10)}}
	}
	work := []struct {
		name string
		f    func() string
	}{
		{"sha256", shaWork}, {"sort", sortWork}, {"json", jsonWork}, {"flate", flateWork}, {"map", mapWork},
		{"goroutines", goroutineWork}, {"stack", func() string { return fmt.Sprint(depth(100000)) }},
		{"panic", panicWork}, {"big", bigWork}, {"text", textWork},
	}
	bench := len(os.Args) > 1 && os.Args[1] == "bench"
	for _, w := range work {
		if !bench {
			fmt.Printf("%-10s %s\n", w.name, w.f())
			continue
		}
		w.f()
		best := time.Duration(1 << 62)
		for i := 0; i < 5; i++ {
			t := time.Now()
			w.f()
			if d := time.Since(t); d < best {
				best = d
			}
		}
		fmt.Printf("%-10s %8.1f ms\n", w.name, float64(best.Microseconds())/1000)
	}
}
