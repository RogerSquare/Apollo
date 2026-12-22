// Pythia VR endpoint: the PC end of an Apple Foveated Streaming session, with no window.
//
// Apple's Windows sample (github.com/apple/StreamingSession, MIT) is a window with a Start button. Its
// session, pairing, discovery and CloudXR classes are separate from that window; this file replaces only the
// class that tied them to it (ConnectionManager), so that another program can run the endpoint: told what to
// do by arguments, told to stop on standard input, and telling what happens as one JSON object a line on
// standard output.
//
// Built together with Apple's files, which stay as they are except for one message box (see build.ps1).
//
// Licensed under the MIT license, as the sample it is built with.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FoveatedStreamingSample;
using Newtonsoft.Json;
using QRCoder;

namespace FoveatedStreaming.WindowsSample
{
    internal sealed class EndpointOptions
    {
        public string BundleId = "dev.rogersquare.pythia";
        public int Port = 55000;
        public string Ip;
        public bool ForceQr;
        public bool TakeOver;
        public bool Verbose;
        public bool ListAddresses;
        public bool WatchInput = true;
        public string QrFile = Path.Combine(Path.GetTempPath(), "pythia-vr-pairing.png");

        public const string Usage =
            "PythiaVrEndpoint [--ip <address>] [--port 55000] [--bundle-id <id>] [--force-qr] [--take-over]\n" +
            "                 [--qr <picture file>] [--verbose] [--no-input] | --list-addresses\n" +
            "  --take-over   close CloudXR programs left running by something else, instead of refusing\n" +
            "  --no-input    do not watch standard input (otherwise the line \"stop\", or its end, stops the endpoint)\n";

        public static EndpointOptions Parse(string[] args)
        {
            var options = new EndpointOptions();
            for (int i = 0; i < args.Length; i++)
            {
                string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value");
                switch (args[i])
                {
                    case "--ip": options.Ip = Next(); break;
                    case "--port": options.Port = int.Parse(Next()); break;
                    case "--bundle-id": options.BundleId = Next(); break;
                    case "--qr": options.QrFile = Next(); break;
                    case "--force-qr": options.ForceQr = true; break;
                    case "--take-over": options.TakeOver = true; break;
                    case "--verbose": options.Verbose = true; break;
                    case "--no-input": options.WatchInput = false; break;
                    case "--list-addresses": options.ListAddresses = true; break;
                    default: throw new ArgumentException($"unknown argument {args[i]}");
                }
            }
            if (options.Port < 1 || options.Port > 65535) throw new ArgumentException("the port has to be between 1 and 65535");
            if (string.IsNullOrWhiteSpace(options.BundleId)) throw new ArgumentException("the bundle ID is empty");
            return options;
        }
    }

    /// <summary>One of this PC's addresses a headset could reach.</summary>
    internal sealed class LocalAddress
    {
        public string ip;
        public string adapter;
        /// <summary>The adapter has a way out to other networks: the home network, as a rule.</summary>
        public bool gateway;
    }

    internal static class LocalAddresses
    {
        /// <summary>
        /// This PC's IPv4 addresses, the likeliest first. The sample took the first address it was handed,
        /// which on a PC with several adapters can be a link-local one nothing can reach.
        /// </summary>
        public static List<LocalAddress> All()
        {
            var found = new List<LocalAddress>();
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                IPInterfaceProperties about;
                try { about = adapter.GetIPProperties(); } catch { continue; }
                bool gateway = about.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var address in about.UnicastAddresses)
                {
                    if (address.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] parts = address.Address.GetAddressBytes();
                    if (parts[0] == 169 && parts[1] == 254) continue;       // link-local: nothing was handed out
                    found.Add(new LocalAddress { ip = address.Address.ToString(), adapter = adapter.Name, gateway = gateway });
                }
            }
            return found.OrderByDescending(a => a.gateway).ToList();
        }
    }

    /// <summary>
    /// Runs the three parts of an endpoint (discovery, the session protocol, CloudXR) and reports what
    /// they do. What Apple's ConnectionManager does, without a window to do it in.
    /// </summary>
    internal sealed class PythiaEndpoint : SessionManagementConnectionObserver
    {
        private readonly EndpointOptions _options;
        private readonly Action<object> _tell;
        private readonly LogBuffer _sessionLog = new LogBuffer();
        private readonly LogBuffer _cloudXRLog = new LogBuffer();

        private SessionManagementConnection _session;
        private CloudXRConnection _cloudXR;
        private BonjourConnection _bonjour;

        private readonly object _stateLock = new object();
        private CloudXRConnection.State _state;
        private bool _serviceStarted;

        public PythiaEndpoint(EndpointOptions options, Action<object> tell)
        {
            _options = options;
            _tell = tell;
        }

        public async Task StartAsync()
        {
            var endpoint = new IPEndPoint(IPAddress.Parse(_options.Ip), _options.Port);

            var leftOver = CloudXRConnection.GetExistingCloudXRProcesses();
            if (leftOver.Any())
            {
                string names = string.Join(", ", leftOver.Select(p => p.ProcessName).Distinct());
                if (!_options.TakeOver)
                {
                    throw new InvalidOperationException($"CloudXR is already running on this PC ({names}). Another endpoint may be using it.");
                }
                foreach (var process in leftOver)
                {
                    try { process.Kill(); } catch { }
                }
                Thread.Sleep(500);
                _tell(new { @event = "took-over", closed = names });
            }

            if (_options.Verbose)
            {
                _sessionLog.LogAdded += line => _tell(new { @event = "log", from = "session", line });
                _cloudXRLog.LogAdded += line => _tell(new { @event = "log", from = "cloudxr", line });
            }

            _session = new SessionManagementConnection(this, endpoint, _options.ForceQr, _sessionLog);
            _cloudXR = new CloudXRConnection(_cloudXRLog);
            _bonjour = new BonjourConnection(_options.BundleId, endpoint);
            _cloudXR.StateChanged += OnCloudXRStateChange;
            _tell(new { @event = "listening", ip = _options.Ip, port = _options.Port, bundle = _options.BundleId });

            await StartServiceAsync();
            _tell(new { @event = "ready", ip = _options.Ip, port = _options.Port });
        }

        /// <summary>Asks NVIDIA's Stream Manager for the CloudXR service, and does not wait for ever.</summary>
        private async Task StartServiceAsync()
        {
            Task started = _cloudXR.UpdateCloudXRPresentation(true);
            if (await Task.WhenAny(started, Task.Delay(TimeSpan.FromSeconds(60))) != started)
            {
                throw new TimeoutException("NVIDIA's CloudXR service did not start within a minute.");
            }
            await started;
            _serviceStarted = true;
        }

        public async Task StopAsync()
        {
            RemoveQr();
            if (_session != null)
            {
                await _session.DisposeAsync();
            }
            if (_cloudXR != null)
            {
                _cloudXR.StateChanged -= OnCloudXRStateChange;
            }
            _cloudXR?.Dispose();
            _bonjour?.Dispose();
            _session = null;
            _cloudXR = null;
            _bonjour = null;
        }

        public override BarcodePayload GenerateBarcode(string clientID)
        {
            return _cloudXR.GenerateBarcode(clientID);
        }

        public override async Task SessionStatusDidChange(SessionInformation session, string sessionStatus, CancellationToken cancellationToken)
        {
            // As in the sample: any change of status means the pairing picture has done its work.
            RemoveQr();
            _tell(new { @event = "session", status = sessionStatus, session = session.sessionID });

            if (sessionStatus == SessionStatus.Waiting)
            {
                bool running;
                lock (_stateLock)
                {
                    running = _state.OpenXRRuntimeIsRunning;
                }
                // The sample starts the service once and trusts that it stays. It was seen going away
                // between one connection and the next, so look, and start it again if it has.
                if (!_serviceStarted || !running)
                {
                    await StartServiceAsync();
                }
                await _session.MediaStreamIsReady(cancellationToken);
            }
        }

        public override Task BarcodePresentationRequested(SessionInformation session)
        {
            // The picture a headset that has not met this PC looks at. It holds a token for this one
            // connection, so it is a file only for as long as it is needed.
            string payload = JsonConvert.SerializeObject(new
            {
                token = session.barcode.clientToken,
                digest = session.barcode.certificateFingerprint,
            });
            using (var generator = new QRCodeGenerator())
            using (var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.L))
            {
                File.WriteAllBytes(_options.QrFile, new PngByteQRCode(data).GetGraphic(20));
            }
            _tell(new { @event = "pair", picture = _options.QrFile });
            return Task.CompletedTask;
        }

        public override Task ConnectionErrorOccurred(string message)
        {
            _tell(new { @event = "error", where = "session", message });
            return Task.CompletedTask;
        }

        private Task OnCloudXRStateChange(CloudXRConnection.State state)
        {
            lock (_stateLock)
            {
                _state = state;
            }
            _tell(new
            {
                @event = "cloudxr",
                headset = state.CloudXRClientIsConnected,
                runtime = state.OpenXRRuntimeIsRunning,
                game = state.GameIsConnected,
                logs = string.IsNullOrEmpty(state.OpenXRLogFilePath) ? null : state.OpenXRLogFilePath,
            });
            return Task.CompletedTask;
        }

        private void RemoveQr()
        {
            try
            {
                if (File.Exists(_options.QrFile))
                {
                    File.Delete(_options.QrFile);
                    _tell(new { @event = "paired-or-moved-on" });
                }
            }
            catch { }
        }
    }

    internal static class EndpointProgram
    {
        private static int Main(string[] args)
        {
            // Our lines go out on the real standard output. Apple's classes write their own notes with
            // Console.WriteLine, among them every message of a session with its tokens: those are dropped
            // here, and can be had without the tokens' lines through --verbose.
            var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
            Console.SetOut(TextWriter.Null);
            var outputLock = new object();
            Action<object> tell = what =>
            {
                lock (outputLock)
                {
                    output.WriteLine(JsonConvert.SerializeObject(what, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
                }
            };

            EndpointOptions options;
            try
            {
                options = EndpointOptions.Parse(args);
            }
            catch (Exception problem)
            {
                tell(new { @event = "error", where = "arguments", message = problem.Message, usage = EndpointOptions.Usage });
                return 2;
            }

            var addresses = LocalAddresses.All();
            if (options.ListAddresses)
            {
                tell(new { @event = "addresses", addresses, chosen = addresses.FirstOrDefault()?.ip });
                return 0;
            }
            if (string.IsNullOrWhiteSpace(options.Ip))
            {
                options.Ip = addresses.FirstOrDefault()?.ip;
            }
            if (string.IsNullOrWhiteSpace(options.Ip) || !IPAddress.TryParse(options.Ip, out _))
            {
                tell(new { @event = "error", where = "address", message = "This PC has no network address a headset could reach." });
                return 3;
            }
            if (!addresses.Any(a => a.ip == options.Ip))
            {
                tell(new { @event = "error", where = "address", message = $"{options.Ip} is not one of this PC's addresses.", addresses });
                return 3;
            }

            var endpoint = new PythiaEndpoint(options, tell);
            var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (sender, pressed) =>
            {
                pressed.Cancel = true;
                stop.Set();
            };
            AppDomain.CurrentDomain.UnhandledException += (sender, failure) =>
            {
                tell(new { @event = "error", where = "endpoint", message = (failure.ExceptionObject as Exception)?.Message ?? "unknown" });
            };

            int result = 0;
            try
            {
                endpoint.StartAsync().GetAwaiter().GetResult();

                if (options.WatchInput)
                {
                    // "stop", or the program that started us going away, ends the endpoint: it must not
                    // be left running with CloudXR behind it.
                    new Thread(() =>
                    {
                        try
                        {
                            string line;
                            while ((line = Console.In.ReadLine()) != null)
                            {
                                if (line.Trim().Equals("stop", StringComparison.OrdinalIgnoreCase)) break;
                            }
                        }
                        catch { }
                        stop.Set();
                    })
                    { IsBackground = true, Name = "input" }.Start();
                }
                stop.Wait();
            }
            catch (Exception problem)
            {
                tell(new { @event = "error", where = "start", message = problem.Message });
                result = 1;
            }

            try
            {
                if (!endpoint.StopAsync().Wait(TimeSpan.FromSeconds(20)))
                {
                    tell(new { @event = "error", where = "stop", message = "Stopping took more than 20 seconds; leaving anyway." });
                }
            }
            catch (Exception problem)
            {
                tell(new { @event = "error", where = "stop", message = problem.Message });
            }
            tell(new { @event = "stopped" });
            return result;
        }
    }
}
