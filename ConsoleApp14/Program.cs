using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ConsoleApp14;

/// <summary>
/// An endless, animated dive into the Mandelbrot set, drawn in 24-bit colour right in the terminal.
/// <para>
/// Each character cell holds two "pixels" by printing the upper-half-block glyph (▀):
/// its foreground colour paints the top pixel and its background colour paints the bottom one.
/// </para>
/// </summary>
class Program
{
    // A famously pretty spot on the edge of the set, in "Seahorse Valley".
    const double TargetRe = -0.743643887037158704752191506114774;
    const double TargetIm = 0.131825904205311970493132056385139;

    // Where the camera starts: the whole set in view.
    const double StartRe = -0.75;
    const double StartIm = 0.0;
    const double StartWidth = 3.5; // width of the complex plane on screen at 1x zoom

    const double ZoomPerFrame = 1.04;
    const double MaxZoom = 1e11; // past this, doubles run out of precision and the image turns to mush
    const int TargetFps = 30;

    static volatile bool _quit;

    readonly record struct Rgb(byte R, byte G, byte B);

    static void Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        EnableAnsiOnWindows();

        if (Console.IsOutputRedirected)
        {
            // No live terminal to animate (e.g. piped to a file, or an IDE run window): print one still frame.
            Console.Write(RenderFrame(cols: 100, rows: 40, zoom: 1, phase: 0, live: false, statusLine: null));
            Console.WriteLine();
            return;
        }

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // let the loop exit cleanly so the terminal gets restored
            _quit = true;
        };

        Console.Write("\e[?1049h\e[?25l"); // switch to the alternate screen, hide the cursor
        try
        {
            Animate();
        }
        finally
        {
            Console.Write("\e[0m\e[?25h\e[?1049l"); // reset colours, show the cursor, restore the screen
        }

        Console.WriteLine("Thanks for zooming!");
    }

    static void Animate()
    {
        var zoom = 1.0;
        var zoomStep = ZoomPerFrame;
        var phase = 0.0;
        var fps = (double)TargetFps;
        var frameBudget = TimeSpan.FromSeconds(1.0 / TargetFps);
        var frameTimer = new Stopwatch();
        (int Cols, int Rows) lastSize = default;

        while (!_quit && !KeyPressed())
        {
            frameTimer.Restart();

            var (cols, rows) = TerminalSize();
            rows -= 1; // keep the bottom line for the status bar
            var prefix = (cols, rows) != lastSize ? "\e[2J" : ""; // clear leftovers after a resize
            lastSize = (cols, rows);

            var status = $" Mandelbrot dive │ zoom {zoom:N0}x │ {MaxIterations(zoom):N0} iterations │ {fps:0} fps │ press any key to quit";
            Console.Write(prefix + RenderFrame(cols, rows, zoom, phase, live: true, status));

            // Dive in until precision runs out, then float back up to the surface, forever.
            zoom *= zoomStep;
            if (zoom >= MaxZoom || zoom <= 1)
            {
                zoom = Math.Clamp(zoom, 1, MaxZoom);
                zoomStep = 1 / zoomStep;
            }
            phase += 0.004; // slowly cycle the palette

            var elapsed = frameTimer.Elapsed;
            if (elapsed < frameBudget)
                Thread.Sleep(frameBudget - elapsed);
            fps = fps * 0.9 + 0.1 / frameTimer.Elapsed.TotalSeconds; // smoothed
        }
    }

    static string RenderFrame(int cols, int rows, double zoom, double phase, bool live, string? statusLine)
    {
        int width = cols, height = rows * 2; // two pixels per character cell
        int maxIter = MaxIterations(zoom);
        double scale = StartWidth / zoom / width; // complex units per pixel

        // Glide the camera from the start position to the target as we zoom, so the target stays put on screen.
        double centerRe = TargetRe + (StartRe - TargetRe) / zoom;
        double centerIm = TargetIm + (StartIm - TargetIm) / zoom;

        var pixels = new Rgb[width * height];
        Parallel.For(0, height, y =>
        {
            double im = centerIm + (height / 2.0 - y) * scale; // +im points up
            for (int x = 0; x < width; x++)
            {
                double re = centerRe + (x - width / 2.0) * scale;
                pixels[y * width + x] = Colorize(Escape(re, im, maxIter), phase);
            }
        });

        var sb = new StringBuilder(cols * rows * 40);
        if (live)
            sb.Append("\e[?2026h"); // begin synchronized update (no tearing on terminals that support it)

        for (int row = 0; row < rows; row++)
        {
            if (live)
                sb.Append($"\e[{row + 1};1H");
            else if (row > 0)
                sb.Append('\n');

            Rgb? fg = null, bg = null;
            for (int x = 0; x < cols; x++)
            {
                var top = pixels[2 * row * width + x];
                var bottom = pixels[(2 * row + 1) * width + x];

                // Only emit colour codes when they change: keeps each frame small.
                if (top != fg) { sb.Append($"\e[38;2;{top.R};{top.G};{top.B}m"); fg = top; }
                if (bottom != bg) { sb.Append($"\e[48;2;{bottom.R};{bottom.G};{bottom.B}m"); bg = bottom; }
                sb.Append('▀');
            }
            sb.Append("\e[0m");
        }

        if (statusLine is not null)
        {
            // Leave the last column empty so writing the final cell can't scroll the screen.
            var text = statusLine.Length >= cols ? statusLine[..Math.Max(cols - 1, 0)] : statusLine.PadRight(cols - 1);
            sb.Append($"\e[{rows + 1};1H\e[1;38;2;20;20;30;48;2;235;200;120m{text}\e[0m");
        }

        if (live)
            sb.Append("\e[?2026l"); // end synchronized update

        return sb.ToString();
    }

    /// <summary>
    /// Iterates z = z² + c and returns a smooth (fractional) escape count, or -1 if c is in the set.
    /// </summary>
    static double Escape(double cr, double ci, int maxIter)
    {
        // The main cardioid and the period-2 bulb are inside the set; skip them without iterating.
        double xq = cr - 0.25, q = xq * xq + ci * ci;
        if (q * (q + xq) <= 0.25 * ci * ci || (cr + 1) * (cr + 1) + ci * ci <= 0.0625)
            return -1;

        double zr = 0, zi = 0, zr2 = 0, zi2 = 0;
        for (int i = 0; i < maxIter; i++)
        {
            zi = 2 * zr * zi + ci;
            zr = zr2 - zi2 + cr;
            zr2 = zr * zr;
            zi2 = zi * zi;

            if (zr2 + zi2 > 256)
            {
                // The fractional part removes the hard bands between whole iteration counts.
                return i + 1 - Math.Log2(Math.Log2(zr2 + zi2) / 2);
            }
        }

        return -1;
    }

    /// <summary>Maps an escape count to a colour with a cosine gradient: a + b·cos(2π(c·t + d)).</summary>
    static Rgb Colorize(double escape, double phase)
    {
        if (escape < 0)
            return new Rgb(0, 0, 0); // inside the set

        double t = Math.Sqrt(escape) * 0.2 + phase;
        return new Rgb(Channel(t, 0.00), Channel(t, 0.15), Channel(t, 0.30));

        static byte Channel(double t, double offset) =>
            (byte)(255 * (0.5 + 0.5 * Math.Cos(2 * Math.PI * (t + offset))));
    }

    // Deeper zooms need more iterations to resolve the finer detail along the edge of the set.
    static int MaxIterations(double zoom) => (int)(150 + 100 * Math.Log2(zoom));

    static (int Cols, int Rows) TerminalSize()
    {
        try
        {
            return (Math.Max(Console.WindowWidth, 10), Math.Max(Console.WindowHeight, 5));
        }
        catch (IOException)
        {
            return (80, 24);
        }
    }

    static bool KeyPressed()
    {
        if (Console.IsInputRedirected || !Console.KeyAvailable)
            return false;

        Console.ReadKey(intercept: true);
        return true;
    }

    // Classic Windows consoles only understand ANSI escape codes once they're switched on.
    static void EnableAnsiOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const int stdOutputHandle = -11;
        const uint enableVirtualTerminalProcessing = 0x0004;

        var handle = GetStdHandle(stdOutputHandle);
        if (GetConsoleMode(handle, out var mode))
            SetConsoleMode(handle, mode | enableVirtualTerminalProcessing);
    }

    [DllImport("kernel32.dll")]
    static extern nint GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll")]
    static extern bool GetConsoleMode(nint hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll")]
    static extern bool SetConsoleMode(nint hConsoleHandle, uint dwMode);
}