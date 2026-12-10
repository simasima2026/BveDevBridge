
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace BveDevBridge;

internal sealed class UdpTransport : IDisposable
{
	internal sealed class Request
	{
		public readonly Dictionary<string, object> Arguments;

		public readonly Dictionary<string, object> Response;

		public readonly EndPoint Remote;

		public readonly long Deadline;

		public readonly int Generation;

		public readonly string Command;

		public bool IsExpired => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > Deadline;

		public Request(Dictionary<string, object> arguments, Dictionary<string, object> response, EndPoint remote, long deadline, int generation)
		{
			Arguments = arguments;
			Response = response;
			Remote = remote;
			Deadline = deadline;
			Generation = generation;
			Command = (arguments.TryGetValue("command", out var value) ? (value as string) : null);
		}
	}

	private const int Port = 10493;

	private const int MaxReplyBytes = 65000;

	private const int MaxInFlight = 64;

	private const int ReceiveBatch = 8;

	private readonly Socket socket;

	private readonly Thread thread;

	private readonly Action wakeDispatcher;

	private readonly Func<Dictionary<string, object>, Dictionary<string, object>> respondToPing;

	private readonly Func<int> readGeneration;

	private readonly BridgeDiagnostics diagnostics;

	private readonly int pid = Process.GetCurrentProcess().Id;

	private readonly byte[] receiveBuffer = new byte[8192];

	private readonly JavaScriptSerializer json = new JavaScriptSerializer
	{
		MaxJsonLength = 4194304,
		RecursionLimit = 16
	};

	private readonly ConcurrentQueue<Request> inbound = new ConcurrentQueue<Request>();

	private readonly ConcurrentQueue<Request> outbound = new ConcurrentQueue<Request>();

	private int inFlight;

	private int stopping;

	public bool HasPending => !inbound.IsEmpty;

	public UdpTransport(Action wakeDispatcher, Func<Dictionary<string, object>, Dictionary<string, object>> respondToPing, Func<int> readGeneration, BridgeDiagnostics diagnostics)
	{
		this.wakeDispatcher = wakeDispatcher;
		this.respondToPing = respondToPing;
		this.readGeneration = readGeneration;
		this.diagnostics = diagnostics;
		socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
		try
		{
			socket.ExclusiveAddressUse = true;
			socket.Bind(new IPEndPoint(IPAddress.Loopback, 10493));
			socket.IOControl(-1744830452, new byte[1], null);
			socket.Blocking = false;
		}
		catch
		{
			socket.Dispose();
			throw;
		}
		thread = new Thread(Run)
		{
			IsBackground = true,
			Name = "BveDevBridge UDP"
		};
	}

	public void Start()
	{
		thread.Start();
	}

	public bool TryTake(out Request request)
	{
		return inbound.TryDequeue(out request);
	}

	public void Complete(Request request)
	{
		outbound.Enqueue(request);
	}

	public static void SetError(Dictionary<string, object> response, string code, string message)
	{
		response["ok"] = false;
		response["code"] = code;
		response["error"] = message;
	}

	private Dictionary<string, object> NewResponse()
	{
		return new Dictionary<string, object>
		{
			["protocol"] = 1,
			["pid"] = pid,
			["ok"] = false,
			["version"] = PluginMain.BridgeVersion
		};
	}

	private void Run()
	{
		while (Volatile.Read(ref stopping) == 0)
		{
			Request result;
			while (outbound.TryDequeue(out result))
			{
				Send(result.Response, result.Remote);
				Interlocked.Decrement(ref inFlight);
			}
			try
			{
				if (!socket.Poll(10000, SelectMode.SelectRead))
				{
					continue;
				}
				for (int i = 0; i < 8; i++)
				{
					EndPoint remoteEP = new IPEndPoint(IPAddress.Any, 0);
					int count = socket.ReceiveFrom(receiveBuffer, ref remoteEP);
					diagnostics?.Record(BridgeDiagnostics.Event.UdpReceived);
					ProcessDatagram(count, remoteEP);
					if (!socket.Poll(0, SelectMode.SelectRead))
					{
						break;
					}
				}
			}
			catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock || ex.SocketErrorCode == SocketError.ConnectionReset || ex.SocketErrorCode == SocketError.MessageSize)
			{
			}
			catch (SocketException ex2)
			{
				if (Volatile.Read(ref stopping) == 0)
				{
					Trace.WriteLine("BveDevBridge receive failed: " + ex2.Message);
					Thread.Sleep(20);
				}
			}
			catch (ObjectDisposedException)
			{
				break;
			}
		}
	}

	private void ProcessDatagram(int count, EndPoint remote)
	{
		Dictionary<string, object> dictionary = NewResponse();
		try
		{
			Dictionary<string, object> dictionary2;
			try
			{
				dictionary2 = json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(receiveBuffer, 0, count));
			}
			catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
			{
				throw new BridgeException("BAD_REQUEST", "Malformed JSON");
			}
			if (dictionary2 == null)
			{
				throw new BridgeException("BAD_REQUEST", "Empty request");
			}
			if (!dictionary2.TryGetValue("id", out var value) || !(value is string { Length: 32 }))
			{
				throw new BridgeException("BAD_REQUEST", "Invalid request ID");
			}
			dictionary["id"] = value;
			if (!dictionary2.TryGetValue("protocol", out var value2) || !(value2 is int num) || num != 1)
			{
				throw new BridgeException("BAD_REQUEST", "Protocol mismatch");
			}
			long num2;
			try
			{
				dictionary2.TryGetValue("deadline_ms", out var value3);
				num2 = Convert.ToInt64(value3, CultureInfo.InvariantCulture);
			}
			catch (Exception ex2) when (ex2 is FormatException || ex2 is InvalidCastException || ex2 is OverflowException)
			{
				throw new BridgeException("BAD_REQUEST", "deadline_ms must be a number");
			}
			long num3 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
			if (num2 < num3 || num2 > num3 + 30000)
			{
				throw new BridgeException("EXPIRED", "Expired or invalid deadline");
			}
			Request request = new Request(dictionary2, dictionary, remote, num2, readGeneration());
			if (request.Command == "ping")
			{
				diagnostics?.Record(BridgeDiagnostics.Event.UdpPing);
				Send(respondToPing(dictionary), remote);
				return;
			}
			if (Interlocked.Increment(ref inFlight) > 64)
			{
				Interlocked.Decrement(ref inFlight);
				throw new BridgeException("BUSY", "Too many requests waiting for BVE");
			}
			inbound.Enqueue(request);
			wakeDispatcher();
			return;
		}
		catch (BridgeException ex3)
		{
			SetError(dictionary, ex3.Code, ex3.Message);
		}
		catch (Exception ex4)
		{
			SetError(dictionary, "INTERNAL", ex4.GetType().Name + ": " + ex4.Message);
		}
		Send(dictionary, remote);
	}

	private void Send(Dictionary<string, object> response, EndPoint remote)
	{
		try
		{
			byte[] bytes = Encoding.UTF8.GetBytes(json.Serialize((object)response));
			if (bytes.Length > 65000)
			{
				Dictionary<string, object> dictionary = NewResponse();
				if (response.TryGetValue("id", out var value))
				{
					dictionary["id"] = value;
				}
				SetError(dictionary, "RESPONSE_TOO_LARGE", "Reply exceeds 65000 bytes; narrow the range or lower limit");
				bytes = Encoding.UTF8.GetBytes(json.Serialize((object)dictionary));
			}
			socket.SendTo(bytes, remote);
		}
		catch (Exception ex)
		{
			if (Volatile.Read(ref stopping) == 0)
			{
				Trace.WriteLine("BveDevBridge reply failed: " + ex.Message);
			}
		}
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref stopping, 1) == 0)
		{
			socket.Dispose();
			if (thread.IsAlive)
			{
				thread.Join(1000);
			}
		}
	}
}
