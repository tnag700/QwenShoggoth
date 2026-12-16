using System;
using System.Collections.Generic;

namespace Shoggoth.Infrastructure.Builds
{
    // Профиль начального состояния Crystal Fall. Кадры RGB 0x00RRGGBB,
    // без привязки к конкретному шрифту, палитре или цвету первой пары.
    public static class CrystalFallFrames
    {
        private const int Width = 256, Height = 320;
        private const int BoardX = 64, BoardY = 48, Cell = 16, Columns = 8, Rows = 16;
        private const int PauseTop = 5, PauseBottom = 11;

        private struct Tile
        {
            public int X, Y, Color;

            public bool Follows(Tile previous, int dx, int dy)
            {
                return X == previous.X + dx && Y == previous.Y + dy &&
                       Contrast(Color, previous.Color) <= 48;
            }
        }

        private sealed class Frame
        {
            public int[] Pixels;
            public int Colors;
            public Tile First, Second;

            public Frame(int[] pixels, bool paused)
            {
                if (pixels == null || pixels.Length != Width * Height)
                    throw new InvalidOperationException("Неверный размер кадра.");
                Pixels = pixels;
                Colors = CheckColors(pixels);
                var pair = FindPair(pixels, paused);
                First = pair[0];
                Second = pair[1];
            }

            // При обычных нажатиях между двумя снимками возможен один тик падения.
            public int Follow(Frame previous, int dx, int maxDrop)
            {
                int dy = First.Y - previous.First.Y;
                if (dy < 0 || dy > maxDrop || !First.Follows(previous.First, dx, dy) ||
                    !Second.Follows(previous.Second, dx, dy))
                    throw new InvalidOperationException("Пара кристаллов не сохранила цвет, форму или ожидаемое положение.");
                return dy;
            }
        }

        public static string Verify(Func<string, int[]> capture, Action<int> press, Action<int> wait,
            Action<string> phase)
        {
            phase("первый кадр");
            wait(350);
            var active = new Frame(capture("play"), false);

            phase("пауза по P");
            press(0x50);
            var pause = new Frame(capture("pause"), true);
            pause.Follow(active, 0, 1);
            wait(1100);
            var hold = new Frame(capture("hold"), true);
            hold.Follow(pause, 0, 0);

            phase("возобновление по P");
            press(0x50);
            var resumed = new Frame(capture("resume"), false);
            resumed.Follow(hold, 0, 1);
            CheckOverlay(active, pause, hold, resumed);

            phase("движение влево");
            press(0x25);
            var left = new Frame(capture("left"), false);
            left.Follow(resumed, -1, 1);
            phase("движение вправо");
            press(0x27);
            var right = new Frame(capture("right"), false);
            right.Follow(left, 1, 1);

            phase("автоматическое падение");
            WaitForGravity(right, capture, wait);
            return "Цветов в кадре — " + active.Colors +
                ". Пауза и продолжение по P, движение пары по стрелкам и падение на две клетки подтверждены.";
        }

        private static void WaitForGravity(Frame previous, Func<string, int[]> capture, Action<int> wait)
        {
            // До 2,7 с на два отдельных смещения без дополнительных нажатий.
            int drops = 0;
            for (int attempt = 0; attempt < 15; ++attempt)
            {
                wait(180);
                var current = new Frame(capture("fall"), false);
                drops += current.Follow(previous, 0, 1);
                if (drops == 2) return;
                previous = current;
            }
            throw new InvalidOperationException("Не зафиксированы два шага падения за 2,7 с ожидания.");
        }

        private static int CheckColors(int[] pixels)
        {
            var counts = new Dictionary<int, int>();
            int significant = 0;
            foreach (int color in pixels)
            {
                int n;
                counts.TryGetValue(color, out n);
                counts[color] = n + 1;
                if (n == 23) significant++;
            }
            if (significant < 5)
                throw new InvalidOperationException("В кадре меньше пяти различимых цветных участков.");
            return counts.Count;
        }

        private static List<Tile> FindPair(int[] pixels, bool paused)
        {
            var pair = new List<Tile>(2);
            int visibleCells = 0;
            for (int y = 0; y < Rows; ++y)
            {
                // На паузе плашка может иметь тот же оттенок, что и фигура.
                if (paused && y >= PauseTop && y < PauseBottom) continue;
                for (int x = 0; x < Columns; ++x)
                {
                    int start = (BoardY + Cell * y) * Width + BoardX + Cell * x;
                    int color = CrystalColor(pixels, start);
                    if (color >= 0) pair.Add(new Tile { X = x, Y = y, Color = color });
                    if (CellHasContrast(pixels, start)) visibleCells++;
                }
            }
            if (visibleCells < 32)
                throw new InvalidOperationException("Не видно сетки игрового поля.");
            if (pair.Count != 2 || Math.Abs(pair[0].X - pair[1].X) + Math.Abs(pair[0].Y - pair[1].Y) != 1)
                throw new InvalidOperationException("На игровом поле не найдены два соседних кристалла.");
            return pair;
        }

        private static bool CellHasContrast(int[] pixels, int start)
        {
            int row = start + (Cell / 2) * Width;
            int center = pixels[row + Cell / 2];
            for (int x = 0; x < Cell; x++)
                if (Contrast(pixels[row + x], center) >= 12) return true;
            return false;
        }

        // Для распознавания берём цветную сердцевину спрайта, без сетки и белых бликов.
        private static int CrystalColor(int[] pixels, int start)
        {
            int red = 0, green = 0, blue = 0, n = 0;
            for (int y = 2; y < Cell - 2; ++y)
            for (int x = 2; x < Cell - 2; ++x)
            {
                int color = pixels[start + y * Width + x];
                int r = color >> 16 & 255, g = color >> 8 & 255, b = color & 255;
                int peak = Math.Max(r, Math.Max(g, b));
                if (peak < 90 || peak - Math.Min(r, Math.Min(g, b)) < 48) continue;
                red += r;
                green += g;
                blue += b;
                ++n;
            }
            if (n < 42) return -1;
            return (red / n << 16) | (green / n << 8) | blue / n;
        }

        private static int Contrast(int a, int b)
        {
            int r = Math.Abs((a >> 16 & 255) - (b >> 16 & 255));
            int g = Math.Abs((a >> 8 & 255) - (b >> 8 & 255));
            int blue = Math.Abs((a & 255) - (b & 255));
            return Math.Max(r, Math.Max(g, blue));
        }

        private static void CheckOverlay(Frame play, Frame paused, Frame hold, Frame restored)
        {
            int changed = 0, stable = 0, removed = 0;
            for (int y = BoardY + Cell * PauseTop; y < BoardY + Cell * PauseBottom; ++y)
            for (int x = BoardX; x < BoardX + Cell * Columns; ++x)
            {
                int i = y * Width + x;
                if (Contrast(play.Pixels[i], paused.Pixels[i]) < 22) continue;
                ++changed;
                if (Contrast(paused.Pixels[i], hold.Pixels[i]) <= 12) ++stable;
                if (Contrast(play.Pixels[i], restored.Pixels[i]) <= 12) ++removed;
            }
            if (changed < 128)
                throw new InvalidOperationException("На поле не появился индикатор паузы.");
            if (stable * 10 < changed * 8)
                throw new InvalidOperationException("Индикатор паузы не держится при ожидании.");
            if (removed * 10 < changed * 8)
                throw new InvalidOperationException("Индикатор паузы не исчез после повторного P.");
        }
    }
}
