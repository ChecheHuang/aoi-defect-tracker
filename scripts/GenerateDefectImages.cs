// 產生展示用的合成面板瑕疵影像（灰階 PNG）：刮痕、亮點、異物、Mura，另加一張看不出缺陷的（模擬機台誤判）。
// 用法：dotnet run scripts/GenerateDefectImages.cs -- [輸出資料夾]
// 不用任何影像套件：自己畫像素、自己編 PNG，固定亂數種子，每次產生的檔案都一樣。
using System.IO.Compression;
using System.Text;

var outputDir = args.Length > 0 ? args[0] : "samples/images";
const int Width = 512;
const int Height = 384;
const int Seed = 20261223;

Directory.CreateDirectory(outputDir);

(string Name, Func<int, int, double> Defect)[] images =
[
    // 細長的弧線，中間亮、兩側快速衰減；尾端漸淡，像是擦過去的痕跡
    ("scratch", (x, y) => Scratch(x, y)),
    // 幾個像素的亮點，外圍一圈淡淡的光暈
    ("bright-spot", (x, y) => 130 * Gaussian(Distance(x, y, 301, 167), 1.2) + 25 * Gaussian(Distance(x, y, 301, 167), 5)),
    // 邊緣清楚的暗色不規則塊：幾個圓疊在一起
    ("particle", (x, y) => -85 * SoftDisk(Math.Min(Math.Min(Distance(x, y, 210, 220) / 11, Distance(x, y, 222, 213) / 8), Distance(x, y, 203, 230) / 6))),
    // 大面積、邊界模糊、對比很低的亮度不均
    ("mura", (x, y) => 14 * Gaussian(Math.Sqrt(Math.Pow((x - 300) / 1.6, 2) + Math.Pow(y - 180, 2)), 55)),
    // 沒有缺陷：只有背景與雜訊，AOI 判 NG 但其實是誤判
    ("no-defect", (_, _) => 0),
];

foreach (var (name, defect) in images)
{
    var random = new Random(Seed);
    var pixels = new byte[Width * Height];
    for (var y = 0; y < Height; y++)
        for (var x = 0; x < Width; x++)
            pixels[y * Width + x] = Clamp(Background(x, y, random) + defect(x, y));

    var path = Path.Combine(outputDir, $"{name}.png");
    File.WriteAllBytes(path, EncodeGrayscalePng(width: Width, height: Height, pixels: pixels));
    Console.WriteLine($"{path}：{new FileInfo(path).Length / 1024} KB");
}

// 面板背景：中灰、上下有一點亮度漸層、每 4 個像素一條較暗的格線（像素矩陣），加上感測器雜訊
static double Background(int x, int y, Random random)
{
    var gradient = 8.0 * y / Height;
    var grid = x % 4 == 0 || y % 4 == 0 ? -6 : 0;
    var noise = (random.NextDouble() + random.NextDouble() - 1) * 5;
    return 118 + gradient + grid + noise;
}

static double Scratch(int x, int y)
{
    // 二次貝茲曲線，取樣找最近距離（影像小，暴力法就夠快）
    (double X, double Y) At(double t) => (
        (1 - t) * (1 - t) * 90 + 2 * (1 - t) * t * 250 + t * t * 430,
        (1 - t) * (1 - t) * 300 + 2 * (1 - t) * t * 120 + t * t * 90);
    var (distance, along) = Enumerable.Range(0, 400)
        .Select(i => i / 399.0)
        .Select(t => (Distance: Distance(x, y, At(t).X, At(t).Y), T: t))
        .MinBy(p => p.Distance);
    var fade = along < 0.8 ? 1 : (1 - along) / 0.2;
    return 95 * fade * Gaussian(distance, 0.9);
}

static double Distance(double x1, double y1, double x2, double y2) => Math.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));

static double Gaussian(double distance, double sigma) => Math.Exp(-distance * distance / (2 * sigma * sigma));

// r 是以半徑為單位的距離：r < 1 在圓內，邊緣在 1 附近一個像素寬的範圍內過渡
static double SoftDisk(double r) => 1 / (1 + Math.Exp((r - 1) * 12));

static byte Clamp(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);

// PNG：簽章 + IHDR + IDAT（zlib 壓縮，每列前面一個 filter byte）+ IEND
static byte[] EncodeGrayscalePng(int width, int height, byte[] pixels)
{
    using var raw = new MemoryStream();
    for (var y = 0; y < height; y++)
    {
        raw.WriteByte(0); // filter: None
        raw.Write(pixels, y * width, width);
    }
    using var compressed = new MemoryStream();
    using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        raw.WriteTo(zlib);

    var header = new byte[13];
    WriteBigEndian(header, 0, width);
    WriteBigEndian(header, 4, height);
    header[8] = 8; // bit depth
    header[9] = 0; // color type: grayscale

    using var png = new MemoryStream();
    png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
    WriteChunk(png, "IHDR", header);
    WriteChunk(png, "IDAT", compressed.ToArray());
    WriteChunk(png, "IEND", []);
    return png.ToArray();
}

static void WriteChunk(Stream output, string type, byte[] data)
{
    var typeBytes = Encoding.ASCII.GetBytes(type);
    var length = new byte[4];
    WriteBigEndian(length, 0, data.Length);
    output.Write(length);
    output.Write(typeBytes);
    output.Write(data);
    var crc = new byte[4];
    WriteBigEndian(crc, 0, (int)Crc32([.. typeBytes, .. data]));
    output.Write(crc);
}

static void WriteBigEndian(byte[] buffer, int offset, int value)
{
    buffer[offset] = (byte)(value >> 24);
    buffer[offset + 1] = (byte)(value >> 16);
    buffer[offset + 2] = (byte)(value >> 8);
    buffer[offset + 3] = (byte)value;
}

// PNG 規格附錄的 CRC-32（多項式 0xEDB88320）
static uint Crc32(byte[] data)
{
    var crc = 0xFFFFFFFFu;
    foreach (var b in data)
    {
        crc ^= b;
        for (var k = 0; k < 8; k++)
            crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
    }
    return ~crc;
}
