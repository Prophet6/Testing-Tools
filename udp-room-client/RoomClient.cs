using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.IO;
using System.Text;
using System.Threading;
using Microsoft.Win32;

internal static class RoomClient
{
	const int PortCensus = 50001;
	const int PortFire = 50002;
	const int PortCommand = 50003;

	static readonly int[] Ports = { PortCensus, PortFire, PortCommand };
	static readonly object Gate = new object();
	static readonly List<string> LogLines = new List<string>();
	static readonly List<string> StartupNotes = new List<string>();
	static readonly HashSet<string> LocalIps = new HashSet<string>();

	const string RuleKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

	static string target = "255.255.255.255";
	static string mac = "AA:BB:CC:DD:EE:10";
	static string raw = "";
	static int row;
	static int col;
	static int rawPort = 2;
	static readonly int[] rowCol = new int[] { 0, 0, 0, 0, 0, 0, 2 };
	static bool editing;
	static bool showHelp;
	static string helpNote = "";
	static string edit = "";
	static string status = "";
	static int typingRow;
	static int typingCol;
	static volatile bool running = true;
	static volatile bool dirty = true;

	static Socket censusSock;
	static Socket fireSock;
	static Socket commandSock;
	static string censusState = "closed";
	static string fireState = "closed";
	static string commandState = "closed";
	static int drawn;

	static int Main(string[] args)
	{
		if (args != null && args.Length == 1 && args[0] == "--self-check")
			return SelfCheck();

		Console.Title = "UDP Room Client";
		LoadLocalIps();
		List<int> missing = MissingPorts();
		if (missing.Count > 0 && !IsAdmin())
		{
			string[] names = new string[missing.Count];
			for (int i = 0; i < missing.Count; i++)
				names[i] = missing[i].ToString();
			Console.WriteLine("This PC is missing an inbound UDP allow rule for " + string.Join(", ", names) + ".");
			Console.WriteLine("Approve the Windows prompt. This window will close, and the menu will open.");
			if (RelaunchElevated())
				return 0;
		}
		else if (missing.Count > 0)
			AddRules(missing);
		else
			StartupNotes.Add("Inbound UDP 50001, 50002, and 50003 are already allowed.");

		try
		{
			Console.CursorVisible = false;
			Console.TreatControlCAsInput = false;
		}
		catch (Exception)
		{
			Console.WriteLine("UDP Room Client needs a console window.");
			return 1;
		}

		Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs cancel)
		{
			cancel.Cancel = true;
			running = false;
		};

		OpenSockets();
		for (int i = 0; i < StartupNotes.Count; i++)
			AddLog(StartupNotes[i]);

		try
		{
			while (running)
			{
				if (dirty)
					Draw();
				if (!running)
					break;
				if (Console.KeyAvailable)
				{
					ConsoleKeyInfo key = Console.ReadKey(true);
					Handle(key);
					dirty = true;
				}
				else
					Thread.Sleep(30);
			}
		}
		catch (InvalidOperationException)
		{
			Console.WriteLine("UDP Room Client needs a console window.");
		}
		finally
		{
			running = false;
			CloseSockets();
			try
			{
				Console.ResetColor();
				Console.CursorVisible = true;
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
		if (!LooksLikeMac("AA:BB:CC:DD:EE:10"))
			fails++;
		if (!LooksLikeMac("aabbccddeeff"))
			fails++;
		if (LooksLikeMac("AA:BB:CC:DD:EE:GG"))
			fails++;
		if (FormatMac("aabbccddeeff") != "AA:BB:CC:DD:EE:FF")
			fails++;
		string sample = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|LPort=50001|Name=Testing-Tools UDP 50001|";
		if (!RuleAllowsPort(sample, 50001) || RuleAllowsPort(sample, 50002))
			fails++;
		string range = "v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|LPort=50002-50003|";
		if (!RuleAllowsPort(range, 50002) || !RuleAllowsPort(range, 50003) || RuleAllowsPort(range, 50004))
			fails++;
		string off = "v2.33|Action=Allow|Active=FALSE|Dir=In|Protocol=17|LPort=50002|";
		if (RuleAllowsPort(off, 50002))
			fails++;
		if (!PortAllowed(PortCensus))
			fails++;
		Console.WriteLine(fails == 0 ? "ok" : ("fail " + fails.ToString()));
		return fails == 0 ? 0 : 1;
	}

	static void LoadLocalIps()
	{
		LocalIps.Add("127.0.0.1");
		try
		{
			IPAddress[] list = Dns.GetHostAddresses(Dns.GetHostName());
			for (int i = 0; i < list.Length; i++)
			{
				if (list[i].AddressFamily == AddressFamily.InterNetwork)
					LocalIps.Add(list[i].ToString());
			}
		}
		catch (Exception)
		{
		}
		try
		{
			Socket probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
			probe.Connect(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 80));
			LocalIps.Add(((IPEndPoint)probe.LocalEndPoint).Address.ToString());
			probe.Close();
		}
		catch (Exception)
		{
		}
	}

	static bool IsAdmin()
	{
		WindowsIdentity id = WindowsIdentity.GetCurrent();
		WindowsPrincipal principal = new WindowsPrincipal(id);
		return principal.IsInRole(WindowsBuiltInRole.Administrator);
	}

	static bool RelaunchElevated()
	{
		try
		{
			ProcessStartInfo psi = new ProcessStartInfo();
			psi.FileName = Process.GetCurrentProcess().MainModule.FileName;
			psi.UseShellExecute = true;
			psi.Verb = "runas";
			psi.WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory;
			Process.Start(psi);
			return true;
		}
		catch (Exception ex)
		{
			StartupNotes.Add("Firewall was not changed (" + ex.Message + "). Inbound replies on a closed port will not arrive.");
			return false;
		}
	}

	static List<int> MissingPorts()
	{
		List<int> missing = new List<int>();
		for (int i = 0; i < Ports.Length; i++)
		{
			if (!PortAllowed(Ports[i]))
				missing.Add(Ports[i]);
		}
		return missing;
	}

	static bool PortAllowed(int port)
	{
		try
		{
			using (RegistryKey key = Registry.LocalMachine.OpenSubKey(RuleKey))
			{
				if (key == null)
					return false;
				string[] names = key.GetValueNames();
				for (int i = 0; i < names.Length; i++)
				{
					string text = key.GetValue(names[i]) as string;
					if (text != null && RuleAllowsPort(text, port))
						return true;
				}
			}
		}
		catch (Exception)
		{
			return false;
		}
		return false;
	}

	static bool RuleAllowsPort(string text, int port)
	{
		if (string.Equals(Field(text, "Active"), "FALSE", StringComparison.OrdinalIgnoreCase))
			return false;
		if (!string.Equals(Field(text, "Action"), "Allow", StringComparison.OrdinalIgnoreCase))
			return false;
		if (!string.Equals(Field(text, "Dir"), "In", StringComparison.OrdinalIgnoreCase))
			return false;
		string protocol = Field(text, "Protocol");
		if (protocol != "17" && !string.Equals(protocol, "UDP", StringComparison.OrdinalIgnoreCase))
			return false;
		string lport = Field(text, "LPort");
		if (lport.Length == 0)
			return true;
		return PortListContains(lport, port);
	}

	static string Field(string text, string name)
	{
		string needle = name + "=";
		int i = 0;
		while (i < text.Length)
		{
			int bar = text.IndexOf('|', i);
			if (bar < 0)
				bar = text.Length;
			string part = text.Substring(i, bar - i);
			if (part.StartsWith(needle, StringComparison.OrdinalIgnoreCase))
				return part.Substring(needle.Length);
			i = bar + 1;
		}
		return "";
	}

	static bool PortListContains(string list, int port)
	{
		string[] parts = list.Split(',');
		for (int i = 0; i < parts.Length; i++)
		{
			string part = parts[i].Trim();
			int dash = part.IndexOf('-');
			if (dash > 0)
			{
				int lo;
				int hi;
				if (int.TryParse(part.Substring(0, dash), out lo) && int.TryParse(part.Substring(dash + 1), out hi))
				{
					if (port >= lo && port <= hi)
						return true;
				}
			}
			else
			{
				int n;
				if (int.TryParse(part, out n) && n == port)
					return true;
			}
		}
		return false;
	}

	static void AddRules(List<int> missing)
	{
		for (int i = 0; i < missing.Count; i++)
		{
			int port = missing[i];
			string name = "UDP Room Client " + port.ToString();
			string add = "advfirewall firewall add rule name=\"" + name + "\" dir=in action=allow protocol=UDP localport=" + port.ToString() + " profile=any";
			string output;
			int code = RunNetsh(add, out output);
			if (code != 0)
			{
				RunNetsh("advfirewall firewall delete rule name=\"" + name + "\"", out output);
				code = RunNetsh(add, out output);
			}
			if (code == 0)
				StartupNotes.Add("Opened inbound UDP " + port.ToString() + ".");
			else
				StartupNotes.Add("Could not open UDP " + port.ToString() + ". " + OneLine(output));
		}
	}

	static int RunNetsh(string args, out string output)
	{
		ProcessStartInfo psi = new ProcessStartInfo();
		psi.FileName = "netsh";
		psi.Arguments = args;
		psi.UseShellExecute = false;
		psi.CreateNoWindow = true;
		psi.RedirectStandardOutput = true;
		psi.RedirectStandardError = true;
		Process proc = Process.Start(psi);
		output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
		proc.WaitForExit();
		return proc.ExitCode;
	}

	static void OpenSockets()
	{
		censusSock = OpenOne(PortCensus, out censusState);
		fireSock = OpenOne(PortFire, out fireState);
		commandSock = OpenOne(PortCommand, out commandState);
	}

	static Socket OpenOne(int port, out string state)
	{
		Socket sock = null;
		try
		{
			sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
			sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
			sock.ExclusiveAddressUse = true;
			sock.Bind(new IPEndPoint(IPAddress.Any, port));
			sock.ReceiveTimeout = 500;
			state = "open";
			Thread thread = new Thread(delegate()
			{
				ReceiveLoop(sock, port);
			});
			thread.IsBackground = true;
			thread.Name = "udp-" + port.ToString();
			thread.Start();
			return sock;
		}
		catch (Exception ex)
		{
			state = "in use";
			StartupNotes.Add("UDP " + port.ToString() + " is already in use. Leave start-udp.bat and start-udp-census.bat closed. (" + ex.Message + ")");
			if (sock != null)
				sock.Close();
			return null;
		}
	}

	static void CloseSockets()
	{
		CloseOne(censusSock);
		CloseOne(fireSock);
		CloseOne(commandSock);
		censusSock = null;
		fireSock = null;
		commandSock = null;
	}

	static void CloseOne(Socket sock)
	{
		if (sock == null)
			return;
		try
		{
			sock.Close();
		}
		catch (Exception)
		{
		}
	}

	static void ReceiveLoop(Socket sock, int port)
	{
		byte[] buf = new byte[2048];
		while (running)
		{
			try
			{
				EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
				int n = sock.ReceiveFrom(buf, ref remote);
				IPEndPoint ip = remote as IPEndPoint;
				string from = ip == null ? "?" : ip.Address.ToString();
				string text = Encoding.ASCII.GetString(buf, 0, n);
				string tag = LocalIps.Contains(from) ? "RX local" : "RX";
				AddLog(tag + " " + port.ToString() + " " + from + " " + Preview(text));
			}
			catch (SocketException)
			{
			}
			catch (ObjectDisposedException)
			{
				break;
			}
		}
	}

	static Socket SocketFor(int port)
	{
		if (port == PortCensus)
			return censusSock;
		if (port == PortFire)
			return fireSock;
		if (port == PortCommand)
			return commandSock;
		return null;
	}

	static bool SendPacket(int port, string payload)
	{
		IPAddress ip;
		if (!IPAddress.TryParse(target, out ip) || ip.AddressFamily != AddressFamily.InterNetwork)
		{
			AddLog("Target must be an IPv4 address.");
			return false;
		}
		Socket sock = SocketFor(port);
		if (sock == null)
		{
			AddLog("UDP " + port.ToString() + " is not open.");
			return false;
		}
		byte[] bytes = Encoding.ASCII.GetBytes(payload);
		try
		{
			sock.SendTo(bytes, new IPEndPoint(ip, port));
			AddLog("TX " + port.ToString() + " to " + ip.ToString() + "  " + payload);
			status = "Sent to " + ip.ToString() + "  " + payload;
			return true;
		}
		catch (Exception ex)
		{
			AddLog("Send failed: " + ex.Message);
			return false;
		}
	}

	static bool MacOk()
	{
		if (LooksLikeMac(mac))
			return true;
		AddLog("MAC must be 12 hex digits or 17 characters with : or -.");
		return false;
	}

	static void SendPower(bool on)
	{
		if (!MacOk())
			return;
		string data = on ? "ON" : "OFF";
		string output = on ? "System_Power_On" : "System_Power_Off";
		if (!SendPacket(PortCommand, mac + ",POWER," + data))
			return;
		Expect(output + " pulses for 0.1s.");
		Expect("Command server IP, MAC, and data update.");
		Expect("The first POWER or PRESET match latches broadcast-received feedback.");
	}

	static void SendPreset(int n)
	{
		if (!MacOk())
			return;
		if (!SendPacket(PortCommand, mac + ",PRESET," + n.ToString()))
			return;
		Expect("System_Preset_" + n.ToString() + " pulses for 0.1s.");
		Expect("Command server IP, MAC, and data update.");
	}

	static void SendFire(bool alarm)
	{
		if (!MacOk())
			return;
		if (alarm)
		{
			if (!SendPacket(PortFire, mac + ",FIRE,ALARM"))
				return;
			Expect("Fire_Alarm_Active goes high.");
			Expect("DSP_Command is DEVICE stopAudio plus a line feed.");
		}
		else
		{
			if (!SendPacket(PortFire, mac + ",FIRE,NORMAL"))
				return;
			Expect("Fire_Alarm_Normal goes high. Fire_Alarm_Active drops.");
			Expect("DSP_Command is DEVICE startAudio plus a line feed.");
		}
		Expect("Broadcast received stays high for 300s after the last FIRE match.");
	}

	static void SendPoll()
	{
		if (!SendPacket(PortCensus, "?POLL"))
			return;
		Expect("Expect unicast !HERE,Processor_MAC,Room Name,Processor_Hostname.");
		Expect("Census_Client_Online_FB is high while the census socket is open.");
	}

	static void SendRaw()
	{
		int port = Ports[rawPort];
		if (!SendPacket(port, raw))
			return;
		if (port == PortCensus)
			Expect("Sent as typed. A census answer is !HERE,MAC,UID,Data.");
		else if (port == PortFire)
			Expect("Fire server IP, MAC, and data update when the packet is MAC,UID,Data.");
		else
			Expect("Command server IP, MAC, and data update when the packet is MAC,UID,Data.");
	}

	static void Expect(string line)
	{
		AddLog("    " + line);
	}

	static void Handle(ConsoleKeyInfo key)
	{
		if (showHelp)
		{
			if (key.Key == ConsoleKey.Enter)
				OpenHelp();
			else if (key.Key == ConsoleKey.Escape || key.Key == ConsoleKey.F1)
				showHelp = false;
			return;
		}
		if (key.Key == ConsoleKey.F1)
		{
			showHelp = true;
			helpNote = "";
			return;
		}
		if (editing)
		{
			HandleEdit(key);
			return;
		}
		if (key.Key == ConsoleKey.Q || key.Key == ConsoleKey.Escape)
		{
			running = false;
			return;
		}
		if (key.Key == ConsoleKey.UpArrow)
			MoveRow(-1);
		else if (key.Key == ConsoleKey.DownArrow)
			MoveRow(1);
		else if (key.Key == ConsoleKey.LeftArrow)
			MoveCol(-1);
		else if (key.Key == ConsoleKey.RightArrow)
			MoveCol(1);
		else if (key.Key == ConsoleKey.Enter)
			Activate();
		else if (key.Key == ConsoleKey.Add)
			SelectAndSendPower(true);
		else if (key.Key == ConsoleKey.Subtract)
			SelectAndSendPower(false);
		else if (key.Key == ConsoleKey.A)
			SelectAndSendFire(true);
		else if (key.Key == ConsoleKey.N)
			SelectAndSendFire(false);
		else if (key.Key == ConsoleKey.P)
		{
			Focus(5, 0);
			SendPoll();
		}
		else
		{
			int n = Digit(key);
			if (n >= 1 && n <= 6)
			{
				Focus(3, n - 1);
				SendPreset(n);
			}
		}
	}

	static void SelectAndSendPower(bool on)
	{
		Focus(2, on ? 0 : 1);
		SendPower(on);
	}

	static void SelectAndSendFire(bool alarm)
	{
		Focus(4, alarm ? 0 : 1);
		SendFire(alarm);
	}

	static int Digit(ConsoleKeyInfo key)
	{
		if (key.Key >= ConsoleKey.D1 && key.Key <= ConsoleKey.D6)
			return key.Key - ConsoleKey.D1 + 1;
		if (key.Key >= ConsoleKey.NumPad1 && key.Key <= ConsoleKey.NumPad6)
			return key.Key - ConsoleKey.NumPad1 + 1;
		return 0;
	}

	static void MoveRow(int delta)
	{
		rowCol[row] = col;
		row += delta;
		if (row < 0)
			row = 6;
		else if (row > 6)
			row = 0;
		col = rowCol[row];
		ClampCol();
		rowCol[row] = col;
		if (row == 6)
			rawPort = col;
	}

	static void MoveCol(int delta)
	{
		col += delta;
		ClampCol();
		rowCol[row] = col;
		if (row == 6)
			rawPort = col;
	}

	static void Focus(int newRow, int newCol)
	{
		rowCol[row] = col;
		row = newRow;
		col = newCol;
		ClampCol();
		rowCol[row] = col;
		if (row == 6)
			rawPort = col;
	}

	static void ClampCol()
	{
		int n = ColCount(row);
		if (col >= n)
			col = n - 1;
		if (col < 0)
			col = 0;
	}

	static int ColCount(int which)
	{
		if (which == 2 || which == 4)
			return 2;
		if (which == 3)
			return 6;
		if (which == 6)
			return 3;
		return 1;
	}

	static void Activate()
	{
		if (row == 0 || row == 1 || row == 6)
		{
			editing = true;
			edit = "";
			status = "Typing";
			return;
		}
		if (row == 2)
			SendPower(col == 0);
		else if (row == 3)
			SendPreset(col + 1);
		else if (row == 4)
			SendFire(col == 0);
		else if (row == 5)
			SendPoll();
	}

	static void HandleEdit(ConsoleKeyInfo key)
	{
		if (key.Key == ConsoleKey.Enter)
		{
			CommitEdit();
			return;
		}
		if (key.Key == ConsoleKey.Escape)
		{
			editing = false;
			status = "Edit cancelled";
			return;
		}
		if (key.Key == ConsoleKey.Backspace)
		{
			if (edit.Length > 0)
				edit = edit.Substring(0, edit.Length - 1);
			return;
		}
		char ch = key.KeyChar;
		if (ch < 32 || ch > 126)
			return;
		int max = row == 0 ? 15 : (row == 1 ? 17 : 240);
		if (edit.Length >= max)
		{
			status = "That field is full";
			return;
		}
		if (row == 0 && !(char.IsDigit(ch) || ch == '.'))
			return;
		if (row == 1 && !IsMacChar(ch))
			return;
		edit += ch;
	}

	static bool IsMacChar(char ch)
	{
		if (ch == ':' || ch == '-')
			return true;
		if (ch >= '0' && ch <= '9')
			return true;
		if (ch >= 'A' && ch <= 'F')
			return true;
		if (ch >= 'a' && ch <= 'f')
			return true;
		return false;
	}

	static void CommitEdit()
	{
		editing = false;
		if (edit.Length == 0)
		{
			status = "Edit cancelled";
			return;
		}
		if (row == 0)
		{
			IPAddress ip;
			if (!IPAddress.TryParse(edit, out ip) || ip.AddressFamily != AddressFamily.InterNetwork)
			{
				status = "Target must be an IPv4 address";
				AddLog(status);
			}
			else
			{
				target = ip.ToString();
				status = "Target " + target;
				AddLog(status);
			}
			return;
		}
		if (row == 1)
		{
			if (!LooksLikeMac(edit))
			{
				status = "MAC must be 12 hex digits or 17 characters with : or -";
				AddLog(status);
			}
			else
			{
				mac = FormatMac(edit);
				status = "MAC " + mac;
				AddLog(status);
			}
			return;
		}
		raw = edit;
		if (raw.Length == 0)
			AddLog("Raw is empty.");
		else
			SendRaw();
	}

	static bool LooksLikeMac(string text)
	{
		if (text == null)
			return false;
		if (text.Length == 12)
			return AllHex(text);
		if (text.Length != 17)
			return false;
		char sep = text[2];
		if (sep != ':' && sep != '-')
			return false;
		if (text[5] != sep || text[8] != sep || text[11] != sep || text[14] != sep)
			return false;
		for (int i = 0; i < 17; i++)
		{
			if (i == 2 || i == 5 || i == 8 || i == 11 || i == 14)
				continue;
			if (!IsHex(text[i]))
				return false;
		}
		return true;
	}

	static bool AllHex(string text)
	{
		for (int i = 0; i < text.Length; i++)
		{
			if (!IsHex(text[i]))
				return false;
		}
		return true;
	}

	static bool IsHex(char ch)
	{
		if (ch >= '0' && ch <= '9')
			return true;
		if (ch >= 'A' && ch <= 'F')
			return true;
		if (ch >= 'a' && ch <= 'f')
			return true;
		return false;
	}

	static string FormatMac(string text)
	{
		text = text.ToUpperInvariant();
		if (text.Length == 12)
		{
			return text.Substring(0, 2) + ":" + text.Substring(2, 2) + ":" + text.Substring(4, 2) + ":"
				+ text.Substring(6, 2) + ":" + text.Substring(8, 2) + ":" + text.Substring(10, 2);
		}
		return text;
	}

	static void AddLog(string line)
	{
		lock (Gate)
		{
			LogLines.Add(line);
			if (LogLines.Count > 200)
				LogLines.RemoveAt(0);
			dirty = true;
		}
	}

	static string[] Snapshot()
	{
		lock (Gate)
		{
			dirty = false;
			return LogLines.ToArray();
		}
	}

	static void Draw()
	{
		string[] log;
		try
		{
			log = Snapshot();
			Console.CursorVisible = false;
			int height = Console.WindowHeight;
			int width = Console.WindowWidth;
			if (showHelp)
			{
				DrawHelpPage(height, width);
				return;
			}
			if (height < 8 || width < 20)
			{
				dirty = true;
				return;
			}
			int y = 0;
			y = WriteLineAt(y, width, "UDP Room Client");
			y = WriteLineAt(y, width, "Sockets  " + SocketWord(PortCensus, censusState) + "   " + SocketWord(PortFire, fireState) + "   " + SocketWord(PortCommand, commandState));
			y = WriteLineAt(y, width, "");
			y = DrawChoiceRow(y, width, 0, "Target", 1);
			y = DrawChoiceRow(y, width, 1, "MAC", 1);
			y = DrawChoiceRow(y, width, 2, "Power", 2);
			y = DrawChoiceRow(y, width, 3, "Preset", 6);
			y = DrawChoiceRow(y, width, 4, "Fire", 2);
			y = DrawChoiceRow(y, width, 5, "Census", 1);
			y = DrawRawRow(y, width);
			y = WriteLineAt(y, width, "");
			if (editing)
			{
				y = WriteLineAt(y, width, "Type the new value. Enter keeps it. Esc cancels. A blank Enter keeps the old value.");
				y = WriteLineAt(y, width, "");
			}
			else
			{
				y = WriteLineAt(y, width, "Arrows move   Enter sends or edits   F1 help   Q quits");
				y = WriteLineAt(y, width, "1-6 preset   Num+ power on   Num- power off   A alarm   N normal   P poll");
			}
			typingRow = y;
			y = WriteTypingLine(y, width);
			y = WriteLineAt(y, width, new string('-', width - 1));
			int room = height - y - 1;
			if (room < 1)
				room = 1;
			List<string> visual = WrapLog(log, width - 1);
			int start = visual.Count - room;
			if (start < 0)
				start = 0;
			if (start < visual.Count && visual[start].Length > 0)
				y = WriteLineAt(y, width, "");
			for (int i = start; i < visual.Count && y < height - 1; i++)
				y = WriteLineAt(y, width, visual[i]);
			while (y < drawn && y < height - 1)
				y = WriteLineAt(y, width, "");
			drawn = y;
			if (editing && typingRow >= 0 && typingRow < height - 1)
			{
				int x = typingCol;
				if (x > width - 2)
					x = width - 2;
				if (x < 0)
					x = 0;
				Console.SetCursorPosition(x, typingRow);
				Console.CursorVisible = true;
			}
			else
			{
				Console.SetCursorPosition(0, 0);
				Console.CursorVisible = false;
			}
		}
		catch (Exception)
		{
			dirty = true;
		}
	}

	static List<string> WrapLog(string[] log, int limit)
	{
		List<string> visual = new List<string>();
		if (limit < 20)
			limit = 20;
		int n = log.Length;
		int[] echoForTx = new int[n];
		bool[] pairedEcho = new bool[n];
		for (int i = 0; i < n; i++)
			echoForTx[i] = -1;
		List<int> waitingTx = new List<int>();
		List<int> waitingRx = new List<int>();
		for (int i = 0; i < n; i++)
		{
			string sent = PayloadOf(log[i]);
			if (sent != null)
			{
				int found = FindWaiting(log, waitingRx, sent, true);
				if (found >= 0)
				{
					echoForTx[i] = waitingRx[found];
					pairedEcho[waitingRx[found]] = true;
					waitingRx.RemoveAt(found);
				}
				else
					waitingTx.Add(i);
			}
			else if (log[i].StartsWith("RX local "))
			{
				string heard = RxPayload(log[i]);
				int found = FindWaiting(log, waitingTx, heard, false);
				if (found >= 0)
				{
					echoForTx[waitingTx[found]] = i;
					pairedEcho[i] = true;
					waitingTx.RemoveAt(found);
				}
				else
					waitingRx.Add(i);
			}
		}

		int index = 0;
		while (index < n)
		{
			if (pairedEcho[index])
			{
				index++;
				continue;
			}
			if (PayloadOf(log[index]) != null)
			{
				visual.Add("");
				AppendWrapped(visual, log[index], limit);
				int tx = index;
				index++;
				while (index < n)
				{
					if (pairedEcho[index])
					{
						index++;
						continue;
					}
					if (log[index].Length > 0 && log[index][0] == ' ')
					{
						AppendWrapped(visual, log[index], limit);
						index++;
						continue;
					}
					break;
				}
				if (echoForTx[tx] >= 0)
					AppendWrapped(visual, log[echoForTx[tx]], limit);
			}
			else
			{
				visual.Add("");
				AppendWrapped(visual, log[index], limit);
				index++;
			}
		}
		return visual;
	}

	static int FindWaiting(string[] log, List<int> indexes, string payload, bool indexesAreRx)
	{
		if (payload == null)
			return -1;
		for (int i = 0; i < indexes.Count; i++)
		{
			string have = indexesAreRx ? RxPayload(log[indexes[i]]) : PayloadOf(log[indexes[i]]);
			if (have != null && have == payload)
				return i;
		}
		return -1;
	}

	static string PayloadOf(string line)
	{
		if (!line.StartsWith("TX "))
			return null;
		int to = line.IndexOf(" to ");
		if (to < 0)
			return null;
		int gap = line.IndexOf("  ", to + 4);
		if (gap < 0 || gap + 2 > line.Length)
			return null;
		return line.Substring(gap + 2);
	}

	static string RxPayload(string line)
	{
		if (!line.StartsWith("RX local "))
			return null;
		int i = "RX local ".Length;
		int port = line.IndexOf(' ', i);
		if (port < 0)
			return null;
		int ip = line.IndexOf(' ', port + 1);
		if (ip < 0 || ip + 1 > line.Length)
			return null;
		return line.Substring(ip + 1);
	}

	static void AppendWrapped(List<string> visual, string text, int limit)
	{
		if (text.Length <= limit)
		{
			visual.Add(text);
			return;
		}
		while (text.Length > limit)
		{
			int cut = limit;
			int space = -1;
			int scan = limit;
			while (scan > 20)
			{
				if (text[scan] == ' ')
				{
					space = scan;
					break;
				}
				scan--;
			}
			if (space > 0)
				cut = space;
			visual.Add(text.Substring(0, cut));
			text = text.Substring(cut).TrimStart();
		}
		visual.Add(text);
	}

	static int DrawChoiceRow(int y, int width, int which, string label, int cells)
	{
		StringBuilder line = new StringBuilder();
		line.Append(Pad(label, 10));
		List<int> starts = new List<int>();
		List<int> lengths = new List<int>();
		for (int c = 0; c < cells; c++)
		{
			string text = CellText(which, c);
			starts.Add(line.Length);
			line.Append(' ');
			line.Append(text);
			line.Append(' ');
			lengths.Add(text.Length + 2);
			line.Append("  ");
		}
		return WriteMarked(y, width, line.ToString(), which, starts, lengths);
	}

	static int DrawRawRow(int y, int width)
	{
		StringBuilder line = new StringBuilder();
		line.Append(Pad("Raw", 10));
		List<int> starts = new List<int>();
		List<int> lengths = new List<int>();
		for (int c = 0; c < 3; c++)
		{
			string text = Ports[c].ToString();
			starts.Add(line.Length);
			line.Append(' ');
			line.Append(text);
			line.Append(' ');
			lengths.Add(text.Length + 2);
			line.Append("  ");
		}
		string body = editing && row == 6 ? Echo(edit) : raw;
		if (body.Length == 0)
			body = "(empty)";
		if (editing && row == 6)
		{
			starts.Add(line.Length);
			line.Append(' ');
			line.Append(body);
			line.Append(' ');
			lengths.Add(body.Length + 2);
		}
		else
		{
			line.Append(body);
			starts.Add(-1);
			lengths.Add(0);
		}
		int markedCol = -1;
		if (row == 6)
			markedCol = editing ? 3 : col;
		return WriteMarked(y, width, line.ToString(), 6, starts, lengths, markedCol);
	}

	static void DrawHelpPage(int height, int width)
	{
		string[] lines = new string[] {
			"UDP Room Client",
			"",
			"Arrow keys move. A line keeps the item you last selected.",
			"Enter sends Power, Preset, Fire, or Census.",
			"Enter on Target, MAC, or Raw lets you type a new value.",
			"Type it, then Enter. Esc cancels. A blank Enter keeps the old value.",
			"",
			"1-6 sends that preset. The number pad does the same.",
			"Numpad + is power on. Numpad - is power off.",
			"A is alarm. N is normal. P asks which rooms answer.",
			"Q quits the program.",
			"",
			"Target is where the packet goes. 255.255.255.255 reaches every room.",
			"MAC is the address written in the packet.",
			"Raw sends only the text you type, on the port you select.",
			"(empty) means Raw has no text yet.",
			"",
			"Under the dashed line, each result is listed on its own.",
			"",
			"Esc closes this page."
		};
		int y = 0;
		int limit = height - 5;
		if (limit < 1)
			limit = 1;
		for (int i = 0; i < lines.Length && y < limit; i++)
			y = WriteLineAt(y, width, lines[i]);
		while (y < limit)
			y = WriteLineAt(y, width, "");
		string note = helpNote.Length == 0 ? "Enter opens the full help in your browser" : helpNote;
		y = WriteLineAt(y, width, note);
		y = WriteLinkLine(y, width, "UDP Room Client.html");
		while (y < drawn && y < height - 1)
			y = WriteLineAt(y, width, "");
		drawn = y;
		try
		{
			Console.SetCursorPosition(0, 0);
			Console.CursorVisible = false;
		}
		catch (ArgumentOutOfRangeException)
		{
		}
	}

	static int WriteLinkLine(int y, int width, string label)
	{
		if (y >= Console.WindowHeight - 1)
			return y;
		try
		{
			Console.SetCursorPosition(0, y);
		}
		catch (ArgumentOutOfRangeException)
		{
			return y;
		}
		int limit = width - 1;
		if (label.Length > limit)
			label = label.Substring(0, limit);
		Console.ForegroundColor = ConsoleColor.Cyan;
		Console.Write(label);
		Console.ResetColor();
		if (label.Length < limit)
			Console.Write(new string(' ', limit - label.Length));
		y = y + 1;
		if (y >= Console.WindowHeight - 1)
			return y;
		try
		{
			Console.SetCursorPosition(0, y);
		}
		catch (ArgumentOutOfRangeException)
		{
			return y;
		}
		string under = new string('_', label.Length);
		Console.ForegroundColor = ConsoleColor.Cyan;
		Console.Write(under);
		Console.ResetColor();
		if (under.Length < limit)
			Console.Write(new string(' ', limit - under.Length));
		return y + 1;
	}

	static void OpenHelp()
	{
		string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "UDP Room Client.html");
		if (!File.Exists(path))
		{
			helpNote = "UDP Room Client.html was not found next to the program";
			return;
		}
		try
		{
			Process.Start(path);
			helpNote = "Opened in your browser";
		}
		catch (Exception ex)
		{
			helpNote = "Could not open the help. " + ex.Message;
		}
	}

	static string Echo(string text)
	{
		if (text.Length == 0)
			return "_";
		return text + "_";
	}

	static int WriteTypingLine(int y, int width)
	{
		string text;
		if (editing)
		{
			text = Pad("Typing", 10) + Echo(edit);
			typingCol = 10 + edit.Length;
		}
		else
		{
			text = status;
			typingCol = 0;
		}
		return WriteLineAt(y, width, text);
	}

	static string CellText(int which, int c)
	{
		if (which == 0)
			return editing && row == 0 ? Echo(edit) : target;
		if (which == 1)
			return editing && row == 1 ? Echo(edit) : mac;
		if (which == 2)
			return c == 0 ? "On" : "Off";
		if (which == 3)
			return (c + 1).ToString();
		if (which == 4)
			return c == 0 ? "Alarm" : "Normal";
		return "Poll";
	}

	static int WriteMarked(int y, int width, string text, int which, List<int> starts, List<int> lengths)
	{
		int marked = (row == which) ? col : -1;
		if (editing && row == which)
			marked = 0;
		return WriteMarked(y, width, text, which, starts, lengths, marked);
	}

	static int WriteMarked(int y, int width, string text, int which, List<int> starts, List<int> lengths, int marked)
	{
		if (y >= Console.WindowHeight - 1)
			return y;
		try
		{
			Console.SetCursorPosition(0, y);
		}
		catch (ArgumentOutOfRangeException)
		{
			return y;
		}
		int limit = width - 1;
		if (limit < 1)
			return y + 1;
		if (text.Length > limit)
			text = text.Substring(0, limit);
		if (marked < 0 || marked >= starts.Count || starts[marked] < 0 || starts[marked] >= text.Length)
		{
			Console.Write(text.PadRight(limit));
			return y + 1;
		}
		int a = starts[marked];
		int b = a + lengths[marked];
		if (b > text.Length)
			b = text.Length;
		Console.Write(text.Substring(0, a));
		Console.BackgroundColor = ConsoleColor.Cyan;
		Console.ForegroundColor = ConsoleColor.Black;
		Console.Write(text.Substring(a, b - a));
		Console.ResetColor();
		if (b < text.Length)
			Console.Write(text.Substring(b));
		int used = text.Length;
		if (used < limit)
			Console.Write(new string(' ', limit - used));
		return y + 1;
	}

	static int WriteLineAt(int y, int width, string text)
	{
		if (y >= Console.WindowHeight - 1)
			return y;
		try
		{
			Console.SetCursorPosition(0, y);
		}
		catch (ArgumentOutOfRangeException)
		{
			return y;
		}
		int limit = width - 1;
		if (text.Length > limit)
			text = text.Substring(0, limit);
		Console.Write(text.PadRight(limit));
		return y + 1;
	}

	static string SocketWord(int port, string state)
	{
		return port.ToString() + " " + state;
	}

	static string Pad(string text, int n)
	{
		if (text.Length >= n)
			return text;
		return text.PadRight(n);
	}

	static string Preview(string text)
	{
		StringBuilder sb = new StringBuilder();
		for (int i = 0; i < text.Length && sb.Length < 180; i++)
		{
			char ch = text[i];
			if (ch == '\r')
				sb.Append("\\r");
			else if (ch == '\n')
				sb.Append("\\n");
			else if (ch < 32 || ch > 126)
				sb.Append('.');
			else
				sb.Append(ch);
		}
		return sb.ToString();
	}

	static string OneLine(string text)
	{
		if (text == null)
			return "";
		text = text.Replace("\r", " ").Replace("\n", " ").Trim();
		if (text.Length > 120)
			return text.Substring(0, 120);
		return text;
	}
}
