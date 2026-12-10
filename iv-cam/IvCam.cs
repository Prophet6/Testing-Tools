using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

// Raw VISCA on TCP 5500, matching IV-CAM PTZ v1.0.
// No 8-byte VISCA-over-IP header. Port stays 5500.

internal static class IvCam
{
	const int Port = 5500;
	const int WakeMs = 1000;

	const int VkLeft = 0x25;
	const int VkUp = 0x26;
	const int VkRight = 0x27;
	const int VkDown = 0x28;
	const int VkReturn = 0x0D;
	const int VkEscape = 0x1B;
	const int VkSpace = 0x20;
	const int VkShift = 0x10;
	const int VkA = 0x41;
	const int VkH = 0x48;
	const int VkP = 0x50;
	const int VkQ = 0x51;
	const int VkW = 0x57;
	const int VkAdd = 0x6B;
	const int VkSubtract = 0x6D;
	const int VkS = 0x53;
	const int VkF1 = 0x70;
	const int VkOem1 = 0xBA;
	const int VkOemPlus = 0xBB;
	const int VkOemComma = 0xBC;
	const int VkOemMinus = 0xBD;
	const int VkOemPeriod = 0xBE;
	const int VkOem7 = 0xDE;
	const int VkOem4 = 0xDB;
	const int VkOem6 = 0xDD;

	const int PowerUnknown = 0;
	const int PowerAwake = 1;
	const int PowerPrivacy = 2;
	const int PowerFault = 3;

	static readonly object Gate = new object();
	static readonly List<byte> Rx = new List<byte>();

	static TcpClient client;
	static NetworkStream stream;
	static Thread linkThread;
	static int desiredGen;
	static string desiredHost = "";

	static int address = 1;
	static int panSpeed = 12;
	static int tiltSpeed = 10;
	static int zoomSpeed = 4;
	static bool armStore;
	static int queuedPreset = -1;
	static int queuedMode;
	static int power;
	static bool powerAsked;
	static bool waking;
	static bool wakeDone;
	static bool minDone;
	static bool privacyAgain;
	static bool askedThisArm;
	static DateTime wakeArmed;

	static string link = "Not connected";
	static string move = "Ready";
	static string reply = "";
	static volatile bool running = true;
	static volatile bool dirty = true;
	static bool editing;
	static bool showHelp;
	static bool armHelp;
	static string editBuffer = "";

	static int sentPan = 3;
	static int sentTilt = 3;
	static int sentZoom;
	static bool wasUp;
	static bool drift;

	static readonly bool[] heldKey = new bool[256];
	static bool edgeEnter;
	static bool edgeQuit;
	static bool edgeHome;
	static bool edgeWake;
	static bool edgePrivacy;
	static bool edgeStop;
	static bool edgeAddr;
	static bool edgeStore;
	static bool edgeEsc;
	static bool edgePanDn;
	static bool edgePanUp;
	static bool edgeTiltDn;
	static bool edgeTiltUp;
	static bool edgeZoomDn;
	static bool edgeZoomUp;
	static bool armEdit;
	static IntPtr consoleInput;
	static int digit = -1;
	static bool digitDone;
	static int drawnRows;

	const uint EnableQuickEdit = 0x0040;
	const uint EnableExtendedFlags = 0x0080;
	const uint EnableMouseInput = 0x0010;
	const uint EnableLineInput = 0x0002;
	const uint EnableEchoInput = 0x0004;
	const ushort KeyEvent = 0x0001;
	const ushort FocusEvent = 0x0010;

	[DllImport("user32.dll")]
	static extern short GetAsyncKeyState(int vKey);

	[DllImport("kernel32.dll", SetLastError = true)]
	static extern IntPtr GetStdHandle(int nStdHandle);

	[DllImport("kernel32.dll", SetLastError = true)]
	static extern bool GetConsoleMode(IntPtr handle, out uint mode);

	[DllImport("kernel32.dll", SetLastError = true)]
	static extern bool SetConsoleMode(IntPtr handle, uint mode);

	[DllImport("kernel32.dll", SetLastError = true)]
	static extern bool GetNumberOfConsoleInputEvents(IntPtr handle, out uint count);

	[DllImport("kernel32.dll", EntryPoint = "ReadConsoleInputW", CharSet = CharSet.Unicode, SetLastError = true)]
	static extern bool ReadConsoleInput(IntPtr handle, [Out] InputRecord[] buffer, uint length, out uint read);

	[StructLayout(LayoutKind.Explicit, Size = 20)]
	struct InputRecord
	{
		[FieldOffset(0)] public ushort EventType;
		[FieldOffset(4)] public int KeyDown;
		[FieldOffset(8)] public ushort Repeat;
		[FieldOffset(10)] public ushort VirtualKey;
		[FieldOffset(12)] public ushort ScanCode;
		[FieldOffset(14)] public ushort Char;
		[FieldOffset(16)] public uint ControlKeyState;
	}

	static int Main(string[] args)
	{
		if (args != null && args.Length == 1 && args[0] == "--self-check")
			return SelfCheck();
		if (args != null && args.Length == 1 && (args[0] == "--help" || args[0] == "/?"))
		{
			Console.WriteLine("IV-CAM PTZ Controller.exe [camera IP]");
			Console.WriteLine("Raw VISCA on TCP port 5500. The IP is the top line.");
			return 0;
		}

		if (args != null && args.Length >= 1)
			SetHost(args[0]);

		Console.Title = "IV-CAM PTZ Controller";
		try
		{
			Console.CursorVisible = false;
			Console.TreatControlCAsInput = false;
			PrepareConsole();
			FitWindow();
		}
		catch (Exception)
		{
			Console.WriteLine("IV-CAM PTZ Controller needs a console window.");
			return 1;
		}

		Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
		{
			e.Cancel = true;
			running = false;
			editing = false;
		};

		linkThread = new Thread(LinkLoop);
		linkThread.IsBackground = true;
		linkThread.Name = "iv-cam";
		linkThread.Start();

		if (desiredHost.Length == 0)
			editing = true;

		try
		{
			while (running)
			{
				PumpInput();
				if (!editing && !showHelp)
					Tick();
				if (dirty)
					Draw();
				Thread.Sleep(30);
			}
		}
		catch (InvalidOperationException)
		{
			Console.WriteLine("IV-CAM PTZ Controller needs a console window.");
		}
		finally
		{
			running = false;
			StopMotion(false);
			CloseLink();
			if (linkThread != null)
				linkThread.Join(4000);
			try
			{
				Console.ResetColor();
				Console.CursorVisible = true;
				Console.Clear();
			}
			catch (Exception)
			{
			}
		}
		return 0;
	}

	static int SelfCheck()
	{
		int fails = 0;
		address = 1;
		Expect(Hex(Home()), "81 01 06 04 FF", ref fails);
		Expect(Hex(PanTilt(1, 3)), "81 01 06 01 0C 0A 01 03 FF", ref fails);
		Expect(Hex(PanTilt(2, 3)), "81 01 06 01 0C 0A 02 03 FF", ref fails);
		Expect(Hex(PanTilt(3, 1)), "81 01 06 01 0C 0A 03 01 FF", ref fails);
		Expect(Hex(PanTilt(3, 2)), "81 01 06 01 0C 0A 03 02 FF", ref fails);
		Expect(Hex(PanTilt(1, 1)), "81 01 06 01 0C 0A 01 01 FF", ref fails);
		Expect(Hex(PanTilt(2, 1)), "81 01 06 01 0C 0A 02 01 FF", ref fails);
		Expect(Hex(PanTilt(1, 2)), "81 01 06 01 0C 0A 01 02 FF", ref fails);
		Expect(Hex(PanTilt(2, 2)), "81 01 06 01 0C 0A 02 02 FF", ref fails);
		Expect(Hex(PanTilt(3, 3)), "81 01 06 01 0C 0A 03 03 FF", ref fails);
		Expect(Hex(ZoomIn()), "81 01 04 07 24 FF", ref fails);
		Expect(Hex(ZoomOut()), "81 01 04 07 34 FF", ref fails);
		Expect(Hex(ZoomStop()), "81 01 04 07 00 FF", ref fails);
		Expect(Hex(Preset(1, 1)), "81 01 04 3F 01 01 FF", ref fails);
		Expect(Hex(Preset(2, 0)), "81 01 04 3F 02 00 FF", ref fails);
		Expect(Hex(Preset(2, 255)), "81 01 04 3F 02 FF FF", ref fails);
		Expect(Hex(Preset(2, 300)), "81 01 04 3F 02 FF FF", ref fails);
		Expect(Hex(WakeCmd()), "81 01 04 00 02 FF", ref fails);
		Expect(Hex(PrivacyCmd()), "81 01 04 00 03 FF", ref fails);
		Expect(Hex(Inquiry()), "81 09 04 00 FF", ref fails);
		address = 2;
		Expect(Hex(Home()), "82 01 06 04 FF", ref fails);
		address = 7;
		Expect(Hex(Home()), "87 01 06 04 FF", ref fails);
		address = 1;

		ResetParse();
		move = "Home";
		Ingest(new byte[] { 0x90, 0x41, 0xFF, 0x90, 0x51, 0xFF }, 6);
		if (move != "Home")
			fails++;
		if (reply != "90 51 FF")
			fails++;

		ResetParse();
		powerAsked = true;
		Ingest(new byte[] { 0x90, 0x50 }, 2);
		if (power != PowerUnknown)
			fails++;
		Ingest(new byte[] { 0x02, 0xFF }, 2);
		if (power != PowerAwake)
			fails++;

		ResetParse();
		powerAsked = true;
		Ingest(new byte[] { 0x90, 0x50, 0x03, 0xFF }, 4);
		if (power != PowerPrivacy)
			fails++;

		ResetParse();
		move = "Home";
		Ingest(new byte[] { 0x90, 0x60, 0x41, 0xFF }, 4);
		if (move != "Not executable")
			fails++;

		ResetParse();
		Ingest(new byte[] { 0x90, 0x60, 0x02, 0xFF }, 4);
		if (move != "Syntax error")
			fails++;

		Console.WriteLine(fails == 0 ? "ok" : ("fail " + fails.ToString()));
		return fails == 0 ? 0 : 1;
	}

	static void Expect(string got, string want, ref int fails)
	{
		if (got == want)
			return;
		Console.WriteLine(got + " != " + want);
		fails++;
	}

	static void ResetParse()
	{
		lock (Gate)
		{
			Rx.Clear();
			power = PowerUnknown;
			powerAsked = false;
			waking = false;
			wakeDone = false;
			minDone = false;
			privacyAgain = false;
			reply = "";
			move = "";
		}
	}

	static void SetHost(string text)
	{
		if (text == null)
			text = "";
		text = text.Trim();
		lock (Gate)
		{
			if (text == desiredHost)
				return;
			desiredHost = text;
			desiredGen++;
			if (text.Length == 0 || text == "0.0.0.0")
				link = "Not connected";
			else
				link = "Waiting";
			dirty = true;
		}
	}

	static void LinkLoop()
	{
		while (running)
		{
			string host;
			int gen;
			lock (Gate)
			{
				host = desiredHost;
				gen = desiredGen;
			}
			if (host.Length == 0 || host == "0.0.0.0")
			{
				Drop("Not connected");
				SleepGen(gen, 200);
				continue;
			}

			TcpClient tcp = null;
			try
			{
				lock (Gate)
				{
					link = "Waiting";
					dirty = true;
				}
				tcp = new TcpClient();
				tcp.NoDelay = true;
				IAsyncResult ar = tcp.BeginConnect(host, Port, null, null);
				bool done = ar.AsyncWaitHandle.WaitOne(3000);
				if (!done || Stale(gen))
				{
					tcp.Close();
					tcp = null;
					if (Stale(gen))
						continue;
					Fail(gen);
					continue;
				}
				tcp.EndConnect(ar);
				if (Stale(gen))
				{
					tcp.Close();
					tcp = null;
					continue;
				}
				NetworkStream ns = tcp.GetStream();
				lock (Gate)
				{
					client = tcp;
					stream = ns;
					link = "Connected";
					power = PowerUnknown;
					powerAsked = true;
					waking = false;
					wakeDone = false;
					minDone = false;
					privacyAgain = false;
					Rx.Clear();
					reply = "";
					dirty = true;
				}
				Transmit(Inquiry());
				byte[] buf = new byte[1024];
				while (running && !Stale(gen))
				{
					if (!tcp.Client.Poll(200000, SelectMode.SelectRead))
						continue;
					if (tcp.Client.Available == 0)
						break;
					int n = ns.Read(buf, 0, buf.Length);
					if (n <= 0)
						break;
					Ingest(buf, n);
				}
			}
			catch (Exception)
			{
			}
			finally
			{
				DropSocket(tcp);
			}
			if (!running || Stale(gen))
				continue;
			Fail(gen);
		}
	}

	static void Fail(int gen)
	{
		Drop("Connection failed");
		SleepGen(gen, 2000);
	}

	static void SleepGen(int gen, int ms)
	{
		int left = ms;
		while (left > 0 && running && !Stale(gen))
		{
			int step = left > 200 ? 200 : left;
			Thread.Sleep(step);
			left -= step;
		}
	}

	static bool Stale(int gen)
	{
		lock (Gate)
			return !running || gen != desiredGen;
	}

	static void Drop(string text)
	{
		NetworkStream ns;
		TcpClient tcp;
		lock (Gate)
		{
			ns = stream;
			tcp = client;
			stream = null;
			client = null;
			power = PowerUnknown;
			powerAsked = false;
			waking = false;
			wakeDone = false;
			minDone = false;
			privacyAgain = false;
			Rx.Clear();
			reply = "";
			if (link != text)
			{
				link = text;
				dirty = true;
			}
		}
		if (ns != null)
		{
			try { ns.Close(); }
			catch (Exception) { }
		}
		if (tcp != null)
		{
			try { tcp.Close(); }
			catch (Exception) { }
		}
	}

	static void DropSocket(TcpClient tcp)
	{
		lock (Gate)
		{
			if (client == tcp)
			{
				stream = null;
				client = null;
				power = PowerUnknown;
				powerAsked = false;
				waking = false;
				Rx.Clear();
			}
		}
		if (tcp != null)
		{
			try { tcp.Close(); }
			catch (Exception) { }
		}
	}

	static void CloseLink()
	{
		lock (Gate)
			desiredGen++;
		Drop("Not connected");
	}

	static bool Transmit(byte[] packet)
	{
		NetworkStream ns;
		lock (Gate)
			ns = stream;
		if (ns == null)
			return false;
		try
		{
			ns.Write(packet, 0, packet.Length);
			return true;
		}
		catch (Exception)
		{
			return false;
		}
	}

	static byte[] Frame(params byte[] body)
	{
		byte[] packet = new byte[body.Length + 2];
		packet[0] = (byte)(0x80 + address);
		Buffer.BlockCopy(body, 0, packet, 1, body.Length);
		packet[packet.Length - 1] = 0xFF;
		return packet;
	}

	static byte[] Home()
	{
		return Frame(0x01, 0x06, 0x04);
	}

	static byte[] WakeCmd()
	{
		return Frame(0x01, 0x04, 0x00, 0x02);
	}

	static byte[] PrivacyCmd()
	{
		return Frame(0x01, 0x04, 0x00, 0x03);
	}

	static byte[] Inquiry()
	{
		return Frame(0x09, 0x04, 0x00);
	}

	static byte[] PanTilt(int pan, int tilt)
	{
		return Frame(0x01, 0x06, 0x01, (byte)panSpeed, (byte)tiltSpeed, (byte)pan, (byte)tilt);
	}

	static byte[] ZoomIn()
	{
		return Frame(0x01, 0x04, 0x07, (byte)(0x20 + zoomSpeed));
	}

	static byte[] ZoomOut()
	{
		return Frame(0x01, 0x04, 0x07, (byte)(0x30 + zoomSpeed));
	}

	static byte[] ZoomStop()
	{
		return Frame(0x01, 0x04, 0x07, 0x00);
	}

	static byte[] ZoomCode(int code)
	{
		if (code > 0)
			return ZoomIn();
		if (code < 0)
			return ZoomOut();
		return ZoomStop();
	}

	static byte[] Preset(int mode, int n)
	{
		if (n < 0)
			n = 0;
		if (n > 255)
			n = 255;
		return Frame(0x01, 0x04, 0x3F, (byte)mode, (byte)n);
	}

	static void Ingest(byte[] buf, int count)
	{
		bool ask = false;
		lock (Gate)
		{
			for (int i = 0; i < count; i++)
				Rx.Add(buf[i]);
			while (true)
			{
				int at = Rx.IndexOf(0xFF);
				if (at < 0)
				{
					if (Rx.Count > 180)
					{
						Rx.Clear();
						move = "Reply overflow";
						dirty = true;
					}
					break;
				}
				byte[] packet = new byte[at + 1];
				for (int i = 0; i < packet.Length; i++)
					packet[i] = Rx[i];
				Rx.RemoveRange(0, packet.Length);
				if (Parse(packet))
					ask = true;
				dirty = true;
			}
		}
		if (ask)
			Transmit(Inquiry());
	}

	static bool Parse(byte[] packet)
	{
		reply = Hex(packet);
		if (packet.Length < 3)
			return false;
		int b2 = packet[1];
		int kind = b2 >> 4;
		bool ask = false;
		if (packet.Length == 4 && b2 == 0x50 && (powerAsked || waking))
		{
			int b3 = packet[2];
			powerAsked = false;
			if (b3 == 2)
			{
				power = PowerAwake;
				if (waking)
					wakeDone = true;
			}
			else if (b3 == 3)
			{
				if (!waking)
					power = PowerPrivacy;
				else if (minDone)
					privacyAgain = true;
			}
			else if (b3 == 4)
			{
				power = PowerFault;
				move = "Power fault";
				waking = false;
				queuedPreset = -1;
			}
		}
		if (waking && !wakeDone && packet.Length == 3 && kind == 5 && b2 != 0x50 && !powerAsked)
		{
			powerAsked = true;
			ask = true;
		}
		if (kind == 6 && packet.Length >= 3)
		{
			move = ErrorName(packet[2]);
			waking = false;
			queuedPreset = -1;
		}
		return ask;
	}

	static string ErrorName(byte code)
	{
		if (code == 2)
			return "Syntax error";
		if (code == 3)
			return "Command buffer full";
		if (code == 4)
			return "Canceled";
		if (code == 5)
			return "No socket";
		if (code == 0x41)
			return "Not executable";
		return "Error";
	}

	static string Hex(byte[] packet)
	{
		string text = "";
		for (int i = 0; i < packet.Length; i++)
		{
			if (i > 0)
				text += " ";
			text += packet[i].ToString("X2");
		}
		return text;
	}

	static void Tick()
	{
		bool enter = Take(ref edgeEnter);
		bool quit = Take(ref edgeQuit);
		bool home = Take(ref edgeHome);
		bool wake = Take(ref edgeWake);
		bool privacy = Take(ref edgePrivacy);
		bool stop = Take(ref edgeStop);
		bool addr = Take(ref edgeAddr);
		bool store = Take(ref edgeStore);
		bool esc = Take(ref edgeEsc);

		if (quit)
		{
			running = false;
			return;
		}
		if (enter)
		{
			StopMotion(false);
			editBuffer = "";
			editing = true;
			armEdit = true;
			dirty = true;
			return;
		}
		if (addr)
		{
			address++;
			if (address > 7)
				address = 1;
			SetMove("Address " + address.ToString());
		}
		if (store)
		{
			armStore = !armStore;
			digit = -1;
			digitDone = true;
			SetMove(armStore ? "Store which preset?" : "Ready");
		}
		if (esc && armStore)
		{
			armStore = false;
			SetMove("Ready");
		}
		if (Take(ref edgePanDn))
			Bump(ref panSpeed, -1, 1, 24, "Pan", false);
		if (Take(ref edgePanUp))
			Bump(ref panSpeed, 1, 1, 24, "Pan", false);
		if (Take(ref edgeTiltDn))
			Bump(ref tiltSpeed, -1, 1, 20, "Tilt", false);
		if (Take(ref edgeTiltUp))
			Bump(ref tiltSpeed, 1, 1, 20, "Tilt", false);
		if (Take(ref edgeZoomDn))
			Bump(ref zoomSpeed, -1, 0, 7, "Zoom", true);
		if (Take(ref edgeZoomUp))
			Bump(ref zoomSpeed, 1, 0, 7, "Zoom", true);
		if (stop)
			StopMotion(true);
		if (wake)
			DoWake();
		bool slept = false;
		if (privacy)
			slept = DoPrivacy();
		SettleLink();
		UpdateWake();
		if (home)
			DoHome();
		UpdateDigit();
		if (!slept)
			ApplyMotion();
	}

	static void DoWake()
	{
		if (!Transmit(WakeCmd()))
		{
			SetMove("Not connected");
			return;
		}
		lock (Gate)
		{
			power = PowerAwake;
			waking = false;
			move = "Wake";
			dirty = true;
		}
	}

	static bool DoPrivacy()
	{
		bool asleep;
		lock (Gate)
			asleep = power == PowerPrivacy;
		if (asleep)
		{
			DoWake();
			return false;
		}
		StopMotion(false);
		if (!Transmit(PrivacyCmd()))
		{
			SetMove("Not connected");
			return true;
		}
		lock (Gate)
		{
			waking = false;
			power = PowerPrivacy;
			move = "Privacy";
			dirty = true;
		}
		return true;
	}

	static void DoHome()
	{
		if (!Online())
		{
			SetMove("Not connected");
			return;
		}
		int state;
		bool pending;
		lock (Gate)
		{
			state = power;
			pending = waking;
		}
		if (state == PowerPrivacy || pending)
		{
			StartWake();
			return;
		}
		if (state == PowerFault)
			return;
		if (!Transmit(Home()))
		{
			SetMove("Not connected");
			return;
		}
		SetMove("Home");
	}

	static void StartWake()
	{
		bool send = false;
		lock (Gate)
		{
			if (waking || power != PowerPrivacy)
				return;
			if (stream == null)
			{
				move = "Not connected";
				dirty = true;
				return;
			}
			waking = true;
			wakeDone = false;
			minDone = false;
			privacyAgain = false;
			askedThisArm = false;
			wakeArmed = DateTime.UtcNow;
			move = "Waking";
			dirty = true;
			send = true;
		}
		if (send)
			Transmit(WakeCmd());
	}

	static void UpdateWake()
	{
		bool ask = false;
		bool fireHome = false;
		bool firePreset = false;
		int fireMode = 0;
		int fireN = -1;
		lock (Gate)
		{
			if (!waking)
			{
				privacyAgain = false;
				return;
			}
			if (!minDone && (DateTime.UtcNow - wakeArmed).TotalMilliseconds >= WakeMs)
				minDone = true;
			if (privacyAgain)
			{
				privacyAgain = false;
				if (minDone && StillHeld())
				{
					minDone = false;
					wakeDone = false;
					askedThisArm = false;
					wakeArmed = DateTime.UtcNow;
				}
				else if (minDone)
				{
					waking = false;
					queuedPreset = -1;
				}
			}
			if (waking && minDone && !wakeDone && !powerAsked && !askedThisArm)
			{
				powerAsked = true;
				askedThisArm = true;
				ask = true;
			}
			if (waking && wakeDone && minDone)
			{
				waking = false;
				fireHome = true;
				if (queuedPreset >= 0)
				{
					firePreset = true;
					fireMode = queuedMode;
					fireN = queuedPreset;
					queuedPreset = -1;
				}
			}
		}
		if (ask)
			Transmit(Inquiry());
		if (fireHome && KeyDown(VkH))
		{
			if (Transmit(Home()))
				SetMove("Home");
		}
		if (firePreset)
			SendPreset(fireMode, fireN);
	}

	static bool StillHeld()
	{
		int pan;
		int tilt;
		int zoom;
		ReadPad(out pan, out tilt, out zoom);
		if (pan != 3 || tilt != 3 || zoom != 0)
			return true;
		if (KeyDown(VkH))
			return true;
		if (digit >= 0 && DigitDown(digit))
			return true;
		if (queuedPreset >= 0)
			return true;
		return false;
	}

	static void Bump(ref int value, int delta, int min, int max, string name, bool zoomAxis)
	{
		int next = value + delta;
		if (next < min)
			next = min;
		if (next > max)
			next = max;
		if (next == value)
			return;
		value = next;
		SetMove(name + " " + next.ToString());
		if (!Online())
			return;
		if (zoomAxis)
		{
			if (sentZoom != 0)
				Transmit(ZoomCode(sentZoom));
		}
		else if (sentPan != 3 || sentTilt != 3)
			Transmit(PanTilt(sentPan, sentTilt));
	}

	static void UpdateDigit()
	{
		if (digit < 0)
			return;
		if (DigitDown(digit))
			return;
		int n = digit;
		bool recall = !digitDone && !armStore;
		digit = -1;
		digitDone = false;
		if (recall)
			SendPreset(2, n);
	}

	static void SendPreset(int mode, int n)
	{
		if (!Online())
		{
			SetMove("Not connected");
			return;
		}
		int state;
		bool pending;
		lock (Gate)
		{
			state = power;
			pending = waking;
		}
		if (state == PowerPrivacy || pending)
		{
			lock (Gate)
			{
				queuedPreset = n;
				queuedMode = mode;
			}
			StartWake();
			SetMove((mode == 1 ? "Store " : "Recall ") + n.ToString() + " when awake");
			return;
		}
		if (!Transmit(Preset(mode, n)))
		{
			SetMove("Not connected");
			return;
		}
		if (mode == 1)
			SetMove("Preset " + n.ToString() + " stored");
		else
			SetMove("Preset " + n.ToString() + " recalled");
	}

	static void ApplyMotion()
	{
		int pan;
		int tilt;
		int zoom;
		ReadPad(out pan, out tilt, out zoom);
		bool want = pan != 3 || tilt != 3 || zoom != 0;
		int state;
		bool pending;
		lock (Gate)
		{
			state = power;
			pending = waking;
		}
		if (!Online())
		{
			if (want)
				SetMove("Not connected");
			return;
		}
		if (want && (state == PowerPrivacy || pending))
		{
			StartWake();
			return;
		}
		if (pending || state == PowerFault)
			return;
		if (pan == sentPan && tilt == sentTilt && zoom == sentZoom)
			return;
		if (pan != sentPan || tilt != sentTilt)
			Transmit(PanTilt(pan, tilt));
		if (zoom != sentZoom)
			Transmit(ZoomCode(zoom));
		sentPan = pan;
		sentTilt = tilt;
		sentZoom = zoom;
		SetMove(MotionName(pan, tilt, zoom));
	}

	static void SettleLink()
	{
		bool up = Online();
		if (!up)
		{
			if (sentPan != 3 || sentTilt != 3 || sentZoom != 0)
				drift = true;
			sentPan = 3;
			sentTilt = 3;
			sentZoom = 0;
			wasUp = false;
			return;
		}
		if (wasUp)
			return;
		wasUp = true;
		if (!drift)
			return;
		drift = false;
		if (PadHeld())
			return;
		Transmit(PanTilt(3, 3));
		Transmit(ZoomStop());
		sentPan = 3;
		sentTilt = 3;
		sentZoom = 0;
		SetMove("Stop");
	}

	static void StopMotion(bool announce)
	{
		bool pan = sentPan != 3 || sentTilt != 3;
		bool zoom = sentZoom != 0;
		sentPan = 3;
		sentTilt = 3;
		sentZoom = 0;
		drift = false;
		if (pan)
			Transmit(PanTilt(3, 3));
		if (zoom)
			Transmit(ZoomStop());
		lock (Gate)
		{
			waking = false;
			queuedPreset = -1;
		}
		armStore = false;
		if (announce)
			SetMove("Stop");
	}

	static bool PadHeld()
	{
		int pan;
		int tilt;
		int zoom;
		ReadPad(out pan, out tilt, out zoom);
		return pan != 3 || tilt != 3 || zoom != 0;
	}

	static void ReadPad(out int pan, out int tilt, out int zoom)
	{
		bool left = KeyDown(VkLeft);
		bool right = KeyDown(VkRight);
		bool up = KeyDown(VkUp);
		bool down = KeyDown(VkDown);
		pan = 3;
		tilt = 3;
		if (left && !right)
			pan = 1;
		else if (right && !left)
			pan = 2;
		if (up && !down)
			tilt = 1;
		else if (down && !up)
			tilt = 2;
		bool zoomIn = KeyDown(VkAdd) || (KeyDown(VkOemPlus) && KeyDown(VkShift));
		bool zoomOut = KeyDown(VkSubtract) || KeyDown(VkOemMinus);
		zoom = 0;
		if (zoomIn && !zoomOut)
			zoom = 1;
		else if (zoomOut && !zoomIn)
			zoom = -1;
	}

	static string MotionName(int pan, int tilt, int zoom)
	{
		string name = "Stop";
		if (pan == 1 && tilt == 1)
			name = "Up left";
		else if (pan == 2 && tilt == 1)
			name = "Up right";
		else if (pan == 1 && tilt == 2)
			name = "Down left";
		else if (pan == 2 && tilt == 2)
			name = "Down right";
		else if (tilt == 1)
			name = "Up";
		else if (tilt == 2)
			name = "Down";
		else if (pan == 1)
			name = "Left";
		else if (pan == 2)
			name = "Right";
		if (zoom > 0)
			name = name == "Stop" ? "Zoom in" : name + " + zoom in";
		else if (zoom < 0)
			name = name == "Stop" ? "Zoom out" : name + " + zoom out";
		return name;
	}

	static bool DigitDown(int n)
	{
		return KeyDown(0x30 + n) || KeyDown(0x60 + n);
	}

	static bool Online()
	{
		lock (Gate)
			return stream != null;
	}

	static void SetMove(string text)
	{
		lock (Gate)
		{
			if (move == text)
				return;
			move = text;
			dirty = true;
		}
	}

	static bool Take(ref bool flag)
	{
		if (!flag)
			return false;
		flag = false;
		return true;
	}

	static bool KeyDown(int vk)
	{
		if (editing || vk < 0 || vk > 255)
			return false;
		return heldKey[vk];
	}

	const int WindowCols = 46;
	const int WindowRows = 17;

	static void FitWindow()
	{
		try
		{
			IntPtr output = GetStdHandle(-11);
			uint mode;
			if (output != IntPtr.Zero && output != new IntPtr(-1) && GetConsoleMode(output, out mode))
			{
				mode |= 0x0004;
				if (SetConsoleMode(output, mode))
					Console.Write("\x1b[8;" + WindowRows.ToString() + ";" + WindowCols.ToString() + "t");
			}
		}
		catch (Exception)
		{
		}
		try
		{
			int cols = WindowCols;
			int rows = WindowRows;
			int maxW = Console.LargestWindowWidth;
			int maxH = Console.LargestWindowHeight;
			if (maxW > 0 && cols > maxW)
				cols = maxW;
			if (maxH > 0 && rows > maxH)
				rows = maxH;
			if (Console.BufferWidth < cols || Console.BufferHeight < rows)
				Console.SetBufferSize(Math.Max(Console.BufferWidth, cols), Math.Max(Console.BufferHeight, rows));
			Console.SetWindowSize(cols, rows);
			Console.SetBufferSize(cols, rows);
			Console.SetWindowPosition(0, 0);
		}
		catch (Exception)
		{
		}
	}

	static void PrepareConsole()
	{
		consoleInput = GetStdHandle(-10);
		uint mode;
		if (consoleInput == IntPtr.Zero || consoleInput == new IntPtr(-1))
			throw new InvalidOperationException("console");
		if (!GetConsoleMode(consoleInput, out mode))
			throw new InvalidOperationException("console");
		mode |= EnableExtendedFlags;
		mode &= ~EnableQuickEdit;
		mode &= ~EnableMouseInput;
		mode &= ~EnableLineInput;
		mode &= ~EnableEchoInput;
		if (!SetConsoleMode(consoleInput, mode))
			throw new InvalidOperationException("console");
	}

	static void PumpInput()
	{
		for (int spin = 0; spin < 8; spin++)
		{
			uint waiting;
			if (!GetNumberOfConsoleInputEvents(consoleInput, out waiting) || waiting == 0)
				break;
			uint batch = waiting > 32 ? 32 : waiting;
			InputRecord[] buf = new InputRecord[batch];
			uint got;
			if (!ReadConsoleInput(consoleInput, buf, batch, out got) || got == 0)
				break;
			for (int i = 0; i < got; i++)
				Dispatch(buf[i]);
		}
		ReleasePhysical();
		if (armEdit && !heldKey[VkReturn])
			armEdit = false;
		if (armHelp && !heldKey[VkF1])
			armHelp = false;
	}

	static void Dispatch(InputRecord rec)
	{
		if (rec.EventType == FocusEvent)
		{
			if (rec.KeyDown == 0)
				DropKeys();
			return;
		}
		if (rec.EventType != KeyEvent)
			return;
		int vk = rec.VirtualKey;
		if (vk < 0 || vk > 255)
			return;
		bool down = rec.KeyDown != 0;
		if (editing)
		{
			heldKey[vk] = down;
			if (down && !armEdit)
				EditKey(vk, (char)rec.Char);
			return;
		}
		if (showHelp)
		{
			heldKey[vk] = down;
			if (down && (vk == VkEscape || (vk == VkF1 && !armHelp)))
			{
				showHelp = false;
				dirty = true;
			}
			return;
		}
		bool was = heldKey[vk];
		heldKey[vk] = down;
		if (!down || was)
			return;
		if (vk == VkF1)
		{
			StopMotion(false);
			showHelp = true;
			armHelp = true;
			dirty = true;
			return;
		}
		int d = DigitOf(vk);
		if (d >= 0)
		{
			if (armStore)
			{
				armStore = false;
				SendPreset(1, d);
				return;
			}
			if (digit < 0)
			{
				digit = d;
				digitDone = false;
			}
		}
		if (vk == VkReturn)
			edgeEnter = true;
		else if (vk == VkQ)
			edgeQuit = true;
		else if (vk == VkH)
			edgeHome = true;
		else if (vk == VkW)
			edgeWake = true;
		else if (vk == VkP)
			edgePrivacy = true;
		else if (vk == VkSpace)
			edgeStop = true;
		else if (vk == VkA)
			edgeAddr = true;
		else if (vk == VkS)
			edgeStore = true;
		else if (vk == VkEscape)
			edgeEsc = true;
		else if (vk == VkOem4)
			edgePanDn = true;
		else if (vk == VkOem6)
			edgePanUp = true;
		else if (vk == VkOemComma)
			edgeTiltDn = true;
		else if (vk == VkOemPeriod)
			edgeTiltUp = true;
		else if (vk == VkOem1)
			edgeZoomDn = true;
		else if (vk == VkOem7)
			edgeZoomUp = true;
	}

	static void EditKey(int vk, char ch)
	{
		if (vk == VkReturn)
		{
			editing = false;
			armEdit = false;
			SetHost(editBuffer);
			SetMove(editBuffer.Trim().Length == 0 ? "Not connected" : "Saved");
			dirty = true;
			return;
		}
		if (vk == VkEscape)
		{
			editing = false;
			armEdit = false;
			dirty = true;
			return;
		}
		if (vk == 0x08)
		{
			if (editBuffer.Length > 0)
				editBuffer = editBuffer.Substring(0, editBuffer.Length - 1);
			dirty = true;
			return;
		}
		if (ch >= 32 && ch != ' ' && editBuffer.Length < 64)
		{
			editBuffer += ch;
			dirty = true;
		}
	}

	static void DropKeys()
	{
		for (int i = 0; i < heldKey.Length; i++)
			heldKey[i] = false;
		digit = -1;
		digitDone = true;
	}

	static void ReleasePhysical()
	{
		for (int i = 0; i < heldKey.Length; i++)
		{
			if (heldKey[i] && (GetAsyncKeyState(i) & 0x8000) == 0)
				heldKey[i] = false;
		}
	}

	static int DigitOf(int vk)
	{
		if (vk >= 0x30 && vk <= 0x39)
			return vk - 0x30;
		if (vk >= 0x60 && vk <= 0x69)
			return vk - 0x60;
		return -1;
	}

	static void Draw()
	{
		string ip;
		string linkText;
		string moveText;
		string replyText;
		int powerState;
		lock (Gate)
		{
			ip = desiredHost;
			linkText = link;
			moveText = move;
			replyText = reply;
			powerState = power;
			dirty = false;
		}

		string shown;
		if (editing)
			shown = editBuffer + "_";
		else if (ip.Length == 0)
			shown = "(enter an address)";
		else
			shown = ip;

		int width = Width();
		if (showHelp)
		{
			DrawHelp(width);
			return;
		}
		string[] lines = new string[]
		{
			Row("IV-CAM PTZ Controller", "TCP 5500", width),
			"",
			Row("IP       " + shown, "", width),
			"Link     " + linkText,
			"Power    " + PowerName(linkText, powerState),
			"Move     " + moveText,
			"Reply    " + (replyText.Length == 0 ? "-" : replyText),
			"",
			"Arrows     hold to pan and tilt",
			"Num + -    hold to zoom    Space stops",
			"H          home",
			"0-9 recall     S then 0-9 stores",
			"W wake   P privacy   A address " + address.ToString(),
			"Enter IP    F1 help    Q quit",
			editing ? "Enter saves. Blank disconnects. Esc cancels." : SpeedLine()
		};

		try
		{
			int rows = Console.WindowHeight - 1;
			if (rows < 1)
				rows = 1;
			int n = lines.Length;
			if (n > rows)
				n = rows;
			for (int i = 0; i < n; i++)
			{
				Console.SetCursorPosition(0, i);
				Console.Write(Fit(lines[i], width));
			}
			for (int i = n; i < drawnRows && i < rows; i++)
			{
				Console.SetCursorPosition(0, i);
				Console.Write(Fit("", width));
			}
			drawnRows = n;
			Console.SetCursorPosition(0, 0);
		}
		catch (Exception)
		{
		}
	}

	static void DrawHelp(int width)
	{
		string[] body = new string[]
		{
			"IV-CAM PTZ Controller",
			"VISCA on TCP 5500",
			"",
			"Arrows     pan and tilt, hold",
			"Num + -    zoom       H home",
			"Space stop    0-9 recall",
			"S, then 0-9   store",
			"[ ]        pan speed",
			", .        tilt    ; ' zoom",
			"W wake   P privacy   A address",
			"Enter      edit the IP    Q quit",
			"",
			"Esc returns",
			"created by RGW"
		};
		int rows = body.Length + 2;
		try
		{
			int limit = Console.WindowHeight - 1;
			if (limit < 1)
				limit = 1;
			int n = rows;
			if (n > limit)
				n = limit;
			for (int i = 0; i < n; i++)
			{
				string line;
				if (i == 0 || i == rows - 1)
					line = new string('*', width);
				else
					line = HelpRow(body[i - 1], width);
				Console.SetCursorPosition(0, i);
				Console.Write(Fit(line, width));
			}
			for (int i = n; i < drawnRows && i < limit; i++)
			{
				Console.SetCursorPosition(0, i);
				Console.Write(Fit("", width));
			}
			drawnRows = n;
			Console.SetCursorPosition(0, 0);
		}
		catch (Exception)
		{
		}
	}

	static string HelpRow(string text, int width)
	{
		if (width < 2)
			return Fit(text, width);
		int inner = width - 2;
		if (text.Length > inner)
			text = text.Substring(0, inner);
		return "*" + text.PadRight(inner) + "*";
	}

	static string SpeedLine()
	{
		return "[ ] pan " + panSpeed.ToString()
			+ "   , . tilt " + tiltSpeed.ToString()
			+ "   ; ' zoom " + zoomSpeed.ToString();
	}

	static string PowerName(string linkText, int powerState)
	{
		if (linkText != "Connected")
			return "-";
		if (powerState == PowerAwake)
			return "Awake";
		if (powerState == PowerPrivacy)
			return "Privacy";
		if (powerState == PowerFault)
			return "Power fault";
		return "Asking";
	}

	static string Row(string left, string right, int width)
	{
		if (right.Length == 0)
			return left;
		int gap = width - left.Length - right.Length;
		if (gap < 1)
			return left;
		return left + new string(' ', gap) + right;
	}

	static string Fit(string text, int width)
	{
		if (text == null)
			text = "";
		if (text.Length > width)
			return text.Substring(0, width);
		if (text.Length == width)
			return text;
		return text.PadRight(width);
	}

	static int Width()
	{
		try
		{
			int w = Console.WindowWidth - 1;
			if (w < 40)
				w = 40;
			if (w > 100)
				w = 100;
			return w;
		}
		catch (Exception)
		{
			return 78;
		}
	}
}
