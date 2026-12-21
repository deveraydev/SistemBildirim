using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace SistemBildirim
{
    internal static class Program
    {
        // Token'ı @BotFather /revoke ile yenilediğinde burayı güncelle
        private const string BotToken = "9241961623:AAEhMpOznGu7r1YC7l1dQp_O2GpOG9iOae4";
        private const string ChatId = "8738314399";

        // Varsayılan ayarlar
        private const bool TumEkranlar = false; // true: tüm monitörler, false: ana ekran
        private const long JpegKalitesi = 80L;  // 1 - 100
        private const int VarsayilanAralikDakika = 15;

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(35) };
        private static readonly SemaphoreSlim GonderimKilit = new SemaphoreSlim(1, 1);

        private static volatile bool _otomatikAktif = true;
        private static volatile int _aralikDakika = VarsayilanAralikDakika;
        private static DateTime _sonOtomatikGonderim = DateTime.MinValue;
        private static long _sonUpdateId = 0;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(
            out ComTypes.FILETIME idleTime,
            out ComTypes.FILETIME kernelTime,
            out ComTypes.FILETIME userTime);

        [STAThread]
        private static void Main()
        {
            bool tekilMi;
            using (var mutex = new Mutex(true, "SistemBildirim_KisiselMonitor", out tekilMi))
            {
                if (!tekilMi)
                    return;

                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                try { SetProcessDPIAware(); } catch { }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayAppContext());
            }
        }

        private sealed class TrayAppContext : ApplicationContext
        {
            private readonly NotifyIcon _tray;
            private readonly ContextMenuStrip _menu;
            private readonly ToolStripMenuItem _otomatikItem;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();

            public TrayAppContext()
            {
                _menu = new ContextMenuStrip();
                var simdiItem = new ToolStripMenuItem("Şimdi Gönder");
                simdiItem.Click += (s, e) => Task.Run(() => DurumGonder("Manuel Gönderim", true, _cts.Token));

                _otomatikItem = new ToolStripMenuItem("Otomatik Gönderim: Açık");
                _otomatikItem.Click += (s, e) =>
                {
                    _otomatikAktif = !_otomatikAktif;
                    if (_otomatikAktif)
                        _sonOtomatikGonderim = DateTime.UtcNow;
                };

                var cikisItem = new ToolStripMenuItem("Çıkış");
                cikisItem.Click += (s, e) => CikisYap();

                _menu.Opening += (s, e) =>
                {
                    _otomatikItem.Text = _otomatikAktif
                        ? "Otomatik Gönderim: Açık (" + _aralikDakika + " dk)"
                        : "Otomatik Gönderim: Kapalı";
                };

                _menu.Items.Add(simdiItem);
                _menu.Items.Add(_otomatikItem);
                _menu.Items.Add(new ToolStripSeparator());
                _menu.Items.Add(cikisItem);

                _tray = new NotifyIcon
                {
                    Icon = SystemIcons.Information,
                    Text = "SistemBildirim İzleyici",
                    ContextMenuStrip = _menu,
                    Visible = true
                };

                Task.Run(() => ArkaPlanBaslat(_cts.Token));
            }

            private void CikisYap()
            {
                try { _cts.Cancel(); } catch { }
                _tray.Visible = false;
                _tray.Dispose();
                _menu.Dispose();
                ExitThread();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    try { _cts.Cancel(); } catch { }
                    _tray.Visible = false;
                    _tray.Dispose();
                    _menu.Dispose();
                    _cts.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private static async Task ArkaPlanBaslat(CancellationToken ct)
        {
            await SonUpdateIdSenkronizeEt(ct).ConfigureAwait(false);

            // Açılışta ilk durum ve ekran görüntüsünü gönder
            _sonOtomatikGonderim = DateTime.UtcNow;
            await DurumGonder("İzleyici Başladı", true, ct).ConfigureAwait(false);

            Task otomatikTask = OtomatikDongu(ct);
            Task dinleyiciTask = TelegramDinleyici(ct);

            await Task.WhenAll(otomatikTask, dinleyiciTask).ConfigureAwait(false);
        }

        private static async Task OtomatikDongu(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(5000, ct).ConfigureAwait(false);
                    if (!_otomatikAktif)
                        continue;

                    if ((DateTime.UtcNow - _sonOtomatikGonderim).TotalMinutes >= _aralikDakika)
                    {
                        _sonOtomatikGonderim = DateTime.UtcNow;
                        await DurumGonder("Periyodik Rapor", true, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch { }
            }
        }

        private static async Task TelegramDinleyici(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    string url = "https://api.telegram.org/bot" + BotToken +
                                 "/getUpdates?timeout=20&offset=" + _sonUpdateId;

                    using (HttpResponseMessage resp = await Http.GetAsync(url, ct).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            await Task.Delay(3000, ct).ConfigureAwait(false);
                            continue;
                        }

                        string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        await GuncellemeleriIsle(json, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(3000, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }

        private static async Task SonUpdateIdSenkronizeEt(CancellationToken ct)
        {
            try
            {
                string url = "https://api.telegram.org/bot" + BotToken + "/getUpdates?offset=-1&timeout=0";
                using (var kisaCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    kisaCts.CancelAfter(6000);
                    using (HttpResponseMessage resp = await Http.GetAsync(url, kisaCts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                            return;

                        string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        MatchCollection matches = Regex.Matches(json, "\"update_id\"\\s*:\\s*(\\d+)");
                        if (matches.Count > 0)
                        {
                            long sonId;
                            if (long.TryParse(matches[matches.Count - 1].Groups[1].Value, out sonId))
                                _sonUpdateId = sonId + 1;
                        }
                    }
                }
            }
            catch { }
        }

        private static async Task GuncellemeleriIsle(string json, CancellationToken ct)
        {
            MatchCollection matches = Regex.Matches(json, "\"update_id\"\\s*:\\s*(\\d+)");
            if (matches.Count == 0)
                return;

            for (int i = 0; i < matches.Count; i++)
            {
                long updateId;
                if (!long.TryParse(matches[i].Groups[1].Value, out updateId))
                    continue;

                if (updateId >= _sonUpdateId)
                    _sonUpdateId = updateId + 1;

                int baslangic = matches[i].Index;
                int bitis = (i + 1 < matches.Count) ? matches[i + 1].Index : json.Length;
                string blok = json.Substring(baslangic, bitis - baslangic);

                // Yalnızca yetkili Chat ID'den gelen komutları işle
                Match chatMatch = Regex.Match(blok, "\"chat\"\\s*:\\s*\\{[^}]*\"id\"\\s*:\\s*(-?\\d+)");
                if (!chatMatch.Success || chatMatch.Groups[1].Value != ChatId)
                    continue;

                Match textMatch = Regex.Match(blok, "\"text\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                if (!textMatch.Success)
                    continue;

                string komutMetni = textMatch.Groups[1].Value.Trim();
                await KomutCalistir(komutMetni, ct).ConfigureAwait(false);
            }
        }

        private static async Task KomutCalistir(string hamMetin, CancellationToken ct)
        {
            string[] parcalar = hamMetin.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parcalar.Length == 0)
                return;

            string komut = parcalar[0].ToLowerInvariant();
            int etPos = komut.IndexOf('@');
            if (etPos > 0)
                komut = komut.Substring(0, etPos);

            switch (komut)
            {
                case "/ekran":
                case "/durum":
                    await DurumGonder("Anlık Durum", true, ct).ConfigureAwait(false);
                    break;

                case "/sistem":
                    await DurumGonder("Canlı Sistem Özeti", false, ct).ConfigureAwait(false);
                    break;

                case "/donanim":
                    await TelegramMesajGonder(DonanimMesajiOlustur(), ct).ConfigureAwait(false);
                    break;

                case "/duraklat":
                    _otomatikAktif = false;
                    await TelegramMesajGonder("Otomatik gönderim <b>duraklatıldı</b>. Komutlarla istediğiniz an rapor alabilirsiniz.", ct).ConfigureAwait(false);
                    break;

                case "/devam":
                    _otomatikAktif = true;
                    _sonOtomatikGonderim = DateTime.UtcNow;
                    await TelegramMesajGonder("Otomatik gönderim <b>devam ediyor</b> (" + _aralikDakika + " dakikada bir).", ct).ConfigureAwait(false);
                    break;

                case "/aralik":
                    int yeniAralik;
                    if (parcalar.Length >= 2 && int.TryParse(parcalar[1], out yeniAralik) && yeniAralik >= 1 && yeniAralik <= 1440)
                    {
                        _aralikDakika = yeniAralik;
                        _sonOtomatikGonderim = DateTime.UtcNow;
                        await TelegramMesajGonder("Gönderim aralığı <b>" + yeniAralik + " dakika</b> olarak güncellendi.", ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await TelegramMesajGonder("Kullanım: <code>/aralik 10</code> (1 ile 1440 dakika arası).", ct).ConfigureAwait(false);
                    }
                    break;

                case "/yardim":
                case "/start":
                    string yardim =
                        "<b>Komutlar</b>\n" +
                        "<code>/ekran</code> veya <code>/durum</code> - Ekran görüntüsü + canlı kullanım\n" +
                        "<code>/sistem</code> - Sadece canlı kullanım metni\n" +
                        "<code>/donanim</code> - Donanım özeti, IP ve UUID\n" +
                        "<code>/aralik 10</code> - Otomatik aralığı dakika olarak değiştir\n" +
                        "<code>/duraklat</code> / <code>/devam</code> - Otomatik gönderimi kontrol et";
                    await TelegramMesajGonder(yardim, ct).ConfigureAwait(false);
                    break;
            }
        }

        private static async Task DurumGonder(string baslik, bool ekranDahil, CancellationToken ct)
        {
            await GonderimKilit.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string mesaj = CanliDurumMesajiOlustur(baslik);
                byte[] ekran = ekranDahil ? EkranGoruntusuAl(TumEkranlar) : null;

                if (ekran != null && ekran.Length > 0)
                {
                    if (mesaj.Length <= 1024)
                    {
                        bool ok = await TelegramFotografGonder(ekran, mesaj, ct).ConfigureAwait(false);
                        if (!ok)
                            await TelegramMesajGonder(mesaj, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await TelegramFotografGonder(ekran, null, ct).ConfigureAwait(false);
                        await TelegramMesajGonder(mesaj, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    if (ekranDahil)
                        mesaj += "\n<i>(Ekran görüntüsü alınamadı - ekran kilitli veya kapalı olabilir.)</i>";
                    await TelegramMesajGonder(mesaj, ct).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                GonderimKilit.Release();
            }
        }

        private static string CanliDurumMesajiOlustur(string baslik)
        {
            string cpu = CpuKullanimAl();
            string ram = CanliRamAl();
            string disk = BosDiskAl();
            string nvidia = NvidiaBilgiAl();
            string uptime = UptimeAl();

            var sb = new StringBuilder();
            sb.AppendLine("<b>" + Enc(baslik) + "</b>");
            sb.AppendLine("<b>Tarih:</b> " + Enc(DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss")));
            sb.AppendLine("<b>PC:</b> " + Enc(Environment.MachineName + " / " + Environment.UserName));
            sb.AppendLine("<b>CPU Kullanımı:</b> " + Enc(cpu));
            sb.AppendLine("<b>RAM:</b> " + Enc(ram));
            if (!string.IsNullOrEmpty(nvidia))
                sb.AppendLine("<b>GPU:</b> " + Enc(nvidia));
            sb.AppendLine("<b>Disk (Boş):</b> " + Enc(disk));
            sb.AppendLine("<b>Açık Kalma:</b> " + Enc(uptime));
            sb.AppendLine("<b>Otomatik:</b> " + (_otomatikAktif ? _aralikDakika + " dk" : "Kapalı"));
            return sb.ToString();
        }

        private static string DonanimMesajiOlustur()
        {
            var gpulist = WmiDegerleri("Win32_VideoController", "Name");
            string gpu = gpulist.Count > 0 ? string.Join(" / ", gpulist) : "Alınamadı";

            var uuidList = WmiDegerleri("Win32_ComputerSystemProduct", "UUID");
            string uuid = uuidList.Count > 0 ? uuidList[0] : "Alınamadı";

            string ip = DisIpAl().GetAwaiter().GetResult();

            var sb = new StringBuilder();
            sb.AppendLine("<b>Donanım Özeti</b>");
            sb.AppendLine("<b>PC / Kullanıcı:</b> " + Enc(Environment.MachineName + " / " + Environment.UserName));
            sb.AppendLine("<b>Dış IP:</b> " + Enc(ip));
            sb.AppendLine("<b>OS:</b> " + Enc(IsletimSistemiAl()));
            sb.AppendLine("<b>CPU:</b> " + Enc(IslemciAl()));
            sb.AppendLine("<b>RAM:</b> " + Enc(RamDonanimAl()));
            sb.AppendLine("<b>GPU:</b> " + Enc(gpu));
            sb.AppendLine("<b>Anakart:</b> " + Enc(AnakartAl()));
            sb.AppendLine("<b>Diskler:</b> " + Enc(DiskDonanimAl()));
            sb.AppendLine("<b>UUID:</b> <code>" + Enc(uuid) + "</code>");
            return sb.ToString();
        }

        private static byte[] EkranGoruntusuAl(bool tumEkranlar)
        {
            try
            {
                Rectangle alan = tumEkranlar
                    ? SystemInformation.VirtualScreen
                    : Screen.PrimaryScreen.Bounds;

                if (alan.Width <= 0 || alan.Height <= 0)
                    return null;

                using (var bmp = new Bitmap(alan.Width, alan.Height, PixelFormat.Format32bppRgb))
                using (var g = Graphics.FromImage(bmp))
                using (var ms = new MemoryStream())
                {
                    g.CopyFromScreen(alan.Left, alan.Top, 0, 0, alan.Size, CopyPixelOperation.SourceCopy);

                    ImageCodecInfo jpegCodec = JpegCodecBul();
                    if (jpegCodec != null)
                    {
                        using (var ep = new EncoderParameters(1))
                        {
                            ep.Param[0] = new EncoderParameter(
                                System.Drawing.Imaging.Encoder.Quality,
                                JpegKalitesi);
                            bmp.Save(ms, jpegCodec, ep);
                        }
                    }
                    else
                    {
                        bmp.Save(ms, ImageFormat.Jpeg);
                    }

                    return ms.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }

        private static ImageCodecInfo JpegCodecBul()
        {
            foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
            {
                if (codec.FormatID == ImageFormat.Jpeg.Guid)
                    return codec;
            }
            return null;
        }

        private static async Task<bool> TelegramFotografGonder(byte[] jpgBytes, string htmlCaption, CancellationToken ct)
        {
            string url = "https://api.telegram.org/bot" + BotToken + "/sendPhoto";
            using (var form = new MultipartFormDataContent())
            {
                form.Add(new StringContent(ChatId), "chat_id");

                if (!string.IsNullOrEmpty(htmlCaption))
                {
                    form.Add(new StringContent(htmlCaption, Encoding.UTF8), "caption");
                    form.Add(new StringContent("HTML"), "parse_mode");
                }

                var fotoIcerik = new ByteArrayContent(jpgBytes);
                fotoIcerik.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                form.Add(fotoIcerik, "photo", "ekran.jpg");

                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeoutCts.CancelAfter(25000);
                    using (HttpResponseMessage yanit = await Http.PostAsync(url, form, timeoutCts.Token).ConfigureAwait(false))
                        return yanit.IsSuccessStatusCode;
                }
            }
        }

        private static async Task TelegramMesajGonder(string htmlMesaj, CancellationToken ct)
        {
            string url = "https://api.telegram.org/bot" + BotToken + "/sendMessage";
            var icerik = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("chat_id", ChatId),
                new KeyValuePair<string, string>("text", htmlMesaj),
                new KeyValuePair<string, string>("parse_mode", "HTML"),
                new KeyValuePair<string, string>("disable_web_page_preview", "true")
            });

            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(15000);
                using (await Http.PostAsync(url, icerik, timeoutCts.Token).ConfigureAwait(false)) { }
            }
        }

        private static ulong FileTimeToUlong(ComTypes.FILETIME ft)
        {
            return (((ulong)(uint)ft.dwHighDateTime) << 32) | (uint)ft.dwLowDateTime;
        }

        private static string CpuKullanimAl()
        {
            try
            {
                ComTypes.FILETIME idle1, kernel1, user1;
                ComTypes.FILETIME idle2, kernel2, user2;
                if (!GetSystemTimes(out idle1, out kernel1, out user1))
                    return "Alınamadı";

                Thread.Sleep(500);

                if (!GetSystemTimes(out idle2, out kernel2, out user2))
                    return "Alınamadı";

                ulong idleDelta = FileTimeToUlong(idle2) - FileTimeToUlong(idle1);
                ulong kernelDelta = FileTimeToUlong(kernel2) - FileTimeToUlong(kernel1);
                ulong userDelta = FileTimeToUlong(user2) - FileTimeToUlong(user1);
                ulong total = kernelDelta + userDelta;
                if (total == 0)
                    return "Alınamadı";

                double kullanim = (total - idleDelta) * 100.0 / total;
                if (kullanim < 0) kullanim = 0;
                if (kullanim > 100) kullanim = 100;
                return "%" + kullanim.ToString("0.0");
            }
            catch { }
            return "Alınamadı";
        }

        private static string CanliRamAl()
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            double toplamKb = Convert.ToDouble(obj["TotalVisibleMemorySize"]);
                            double bosKb = Convert.ToDouble(obj["FreePhysicalMemory"]);
                            double kullanilanKb = toplamKb - bosKb;
                            double toplamGb = toplamKb / (1024.0 * 1024.0);
                            double kullanilanGb = kullanilanKb / (1024.0 * 1024.0);
                            double yuzde = (kullanilanKb * 100.0) / toplamKb;
                            return string.Format("{0:0.0} / {1:0.0} GB (%{2:0.0})", kullanilanGb, toplamGb, yuzde);
                        }
                    }
                }
            }
            catch { }
            return "Alınamadı";
        }

        private static string BosDiskAl()
        {
            var parcalar = new List<string>();
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    if (!d.IsReady || d.DriveType != DriveType.Fixed)
                        continue;

                    double bosGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    double toplamGb = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                    string ad = d.Name.TrimEnd('\\');
                    parcalar.Add(string.Format("{0} {1:0.0}/{2:0.0} GB", ad, bosGb, toplamGb));
                }
            }
            catch { }
            return parcalar.Count > 0 ? string.Join(" | ", parcalar) : "Alınamadı";
        }

        private static string UptimeAl()
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT LastBootUpTime FROM Win32_OperatingSystem"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            string str = obj["LastBootUpTime"]?.ToString();
                            if (!string.IsNullOrEmpty(str))
                            {
                                DateTime boot = ManagementDateTimeConverter.ToDateTime(str);
                                TimeSpan sure = DateTime.Now - boot;
                                if (sure.Days > 0)
                                    return string.Format("{0} gün {1} sa {2} dk", sure.Days, sure.Hours, sure.Minutes);
                                return string.Format("{0} sa {1} dk", sure.Hours, sure.Minutes);
                            }
                        }
                    }
                }
            }
            catch { }
            return "Alınamadı";
        }

        private static string NvidiaBilgiAl()
        {
            try
            {
                string yol = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
                if (!File.Exists(yol))
                    return null;

                var psi = new ProcessStartInfo
                {
                    FileName = yol,
                    Arguments = "--query-gpu=name,utilization.gpu,temperature.gpu,memory.used,memory.total --format=csv,noheader,nounits",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };

                using (var p = Process.Start(psi))
                {
                    if (p == null)
                        return null;

                    var okuma = p.StandardOutput.ReadToEndAsync();
                    if (!okuma.Wait(2000))
                    {
                        try { p.Kill(); } catch { }
                        return null;
                    }
                    p.WaitForExit(500);

                    string cikti = okuma.Result.Trim();
                    if (string.IsNullOrEmpty(cikti))
                        return null;

                    string[] satirlar = cikti.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    var sonuc = new List<string>();
                    foreach (string satir in satirlar)
                    {
                        string[] d = satir.Split(',');
                        if (d.Length >= 5)
                        {
                            sonuc.Add(string.Format("{0} (%{1} | {2}°C | {3}/{4} MB)",
                                d[0].Trim(), d[1].Trim(), d[2].Trim(), d[3].Trim(), d[4].Trim()));
                        }
                    }
                    return sonuc.Count > 0 ? string.Join(" / ", sonuc) : null;
                }
            }
            catch { }
            return null;
        }

        private static async Task<string> DisIpAl()
        {
            try
            {
                using (var timeoutCts = new CancellationTokenSource(4000))
                using (HttpResponseMessage resp = await Http.GetAsync("https://api.ipify.org", timeoutCts.Token).ConfigureAwait(false))
                {
                    if (resp.IsSuccessStatusCode)
                    {
                        string ip = (await resp.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();
                        if (!string.IsNullOrEmpty(ip))
                            return ip;
                    }
                }
            }
            catch { }
            return "Alınamadı";
        }

        private static string IsletimSistemiAl()
        {
            var caption = WmiDegerleri("Win32_OperatingSystem", "Caption");
            var arch = WmiDegerleri("Win32_OperatingSystem", "OSArchitecture");
            if (caption.Count == 0) return "Alınamadı";
            return arch.Count > 0 ? caption[0] + " (" + arch[0] + ")" : caption[0];
        }

        private static string IslemciAl()
        {
            var ad = WmiDegerleri("Win32_Processor", "Name");
            var cekirdek = WmiDegerleri("Win32_Processor", "NumberOfCores");
            var izlek = WmiDegerleri("Win32_Processor", "NumberOfLogicalProcessors");
            if (ad.Count == 0) return "Alınamadı";
            if (cekirdek.Count > 0 && izlek.Count > 0)
                return ad[0] + " (" + cekirdek[0] + "C/" + izlek[0] + "T)";
            return ad[0];
        }

        private static string RamDonanimAl()
        {
            try
            {
                double toplamGb = 0;
                using (var searcher = new ManagementObjectSearcher("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            if (obj["TotalPhysicalMemory"] != null)
                                toplamGb = Convert.ToDouble(obj["TotalPhysicalMemory"]) / (1024.0 * 1024.0 * 1024.0);
                        }
                    }
                }

                string boyut = toplamGb > 0 ? toplamGb.ToString("0.0") + " GB" : "Alınamadı";
                var moduller = WmiDegerleri("Win32_PhysicalMemory", "Speed");
                if (moduller.Count > 0 && toplamGb > 0)
                {
                    var hizlar = new HashSet<string>();
                    foreach (var h in moduller)
                    {
                        if (h != "0") hizlar.Add(h + " MHz");
                    }
                    string detay = moduller.Count + " modül";
                    if (hizlar.Count > 0)
                        detay += ", " + string.Join("/", hizlar);
                    return boyut + " (" + detay + ")";
                }
                return boyut;
            }
            catch { }
            return "Alınamadı";
        }

        private static string AnakartAl()
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            string uretici = obj["Manufacturer"]?.ToString().Trim() ?? "";
                            string model = obj["Product"]?.ToString().Trim() ?? "";
                            string birlesik = (uretici + " " + model).Trim();
                            if (!string.IsNullOrEmpty(birlesik))
                                return birlesik;
                        }
                    }
                }
            }
            catch { }
            return "Alınamadı";
        }

        private static string DiskDonanimAl()
        {
            var diskler = new List<string>();
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT Model, Size FROM Win32_DiskDrive"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            string model = obj["Model"]?.ToString().Trim() ?? "";
                            string boyut = "";
                            if (obj["Size"] != null)
                            {
                                double gb = Convert.ToDouble(obj["Size"]) / (1024.0 * 1024.0 * 1024.0);
                                if (gb > 0) boyut = " (" + Math.Round(gb) + " GB)";
                            }
                            if (!string.IsNullOrEmpty(model))
                                diskler.Add(model + boyut);
                        }
                    }
                }
            }
            catch { }
            return diskler.Count > 0 ? string.Join(" / ", diskler) : "Alınamadı";
        }

        private static List<string> WmiDegerleri(string sinif, string alan)
        {
            var sonuc = new List<string>();
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT " + alan + " FROM " + sinif))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            var val = obj[alan];
                            if (val != null)
                            {
                                string metin = val.ToString().Trim();
                                if (!string.IsNullOrEmpty(metin))
                                    sonuc.Add(metin);
                            }
                        }
                    }
                }
            }
            catch { }
            return sonuc;
        }

        private static string Enc(string s)
        {
            return WebUtility.HtmlEncode(string.IsNullOrEmpty(s) ? "-" : s);
        }
    }
}