using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Threading;
using AeroCtl.UI.SoftwareFan;
using AeroCtl.UI.Themes;
using Microsoft.Win32;

namespace AeroCtl.UI;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App
{
	/// <summary>
	/// AeroCtl Plus's version (shown in the window and the events log; the setup has its own copy in AeroCtlPlus.nsi).
	/// </summary>
	public const string Version = "1.8.1";

	private const int notificationTimeout = 3000;
	private const string messengerName = "AeroCtl.Messenger";
	private static readonly IntPtr hwndMessage = new(-3);
	private static readonly uint showMessage = RegisterWindowMessage("AeroCtl.ShowWindow");

	/// <summary>
	/// Set when AeroCtl is really quitting (closing the window only hides it to the tray).
	/// </summary>
	public static bool ExitRequested { get; private set; }

	private Messenger messenger;
	private ToolStripMenuItem gameModeMenuItem;
	private ToolStripMenuItem fanMenuItem;
	private string lastTrayText;
	private Icon logoIcon;
	private readonly TrayIconRenderer trayRenderer = new();
	private bool trayShowsLogo = true;
	private readonly DateTime startTime = DateTime.UtcNow;

	private readonly string title;
	private readonly CancellationTokenSource cancellationTokenSource;
	private NotifyIcon trayIcon;
	private Aero aero;
	private AeroController controller;
	private Task updateTask;

	private readonly object windowLock;
	private MainWindow window;

	// Fn key pop-ups.
	private OsdWindow osd;
	private ManagementEventWatcher gigabyteEvents;
	private readonly HashSet<string> loggedKeys = new();
	private (int Level, DateTime At) lastBacklight = (-1, DateTime.MinValue);
	private Mutex singleInstanceMutex;

	public App()
	{
		this.title = typeof(App).Assembly.GetCustomAttribute<AssemblyTitleAttribute>()?.Title ?? typeof(App).Assembly.GetName().Name;
		this.cancellationTokenSource = new CancellationTokenSource();
		this.windowLock = new object();
	}

	protected override void OnStartup(StartupEventArgs e)
	{
		base.OnStartup(e);

		ThemeManager.Apply(AeroSettings.Default.Theme);

		// Preview mode: draws the window into a picture without touching the hardware (used to check the layout).
		int renderIndex = Array.IndexOf(e.Args, "--render-ui");
		if (renderIndex >= 0)
		{
			this.renderUi(e.Args, renderIndex);
			return;
		}

		// Already running (e.g. opened again from the taskbar)? Bring up that copy's window instead.
		IntPtr existing = FindWindowEx(hwndMessage, IntPtr.Zero, null, messengerName);
		if (existing != IntPtr.Zero)
		{
			AllowSetForegroundWindow(-1);
			PostMessage(existing, showMessage, IntPtr.Zero, IntPtr.Zero);
			ExitRequested = true;
			this.Shutdown();
			return;
		}

		// The laptop's firmware interface needs admin rights: restart as admin (Windows asks the user).
		if (!isElevated())
		{
			try
			{
				Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
				{
					UseShellExecute = true,
					Verb = "runas",
					WorkingDirectory = AppContext.BaseDirectory,
					Arguments = string.Join(" ", e.Args.Select(a => $"\"{a}\"")),
				});
			}
			catch (Win32Exception)
			{
				// The user said no.
			}

			ExitRequested = true;
			this.Shutdown();
			return;
		}

		// Only one AeroCtl at a time: two copies (e.g. one from a scheduled task and one from a startup shortcut)
		// would fight over the fans.
		this.singleInstanceMutex = new Mutex(true, "AeroCtl.UI.SingleInstance", out bool createdNew);
		if (!createdNew)
		{
			this.singleInstanceMutex.Dispose();
			this.singleInstanceMutex = null;
			ExitRequested = true;
			this.Shutdown();
			return;
		}

		// Lets other copies ask this one to show its window.
		this.messenger = new Messenger(() =>
		{
			// At login a startup shortcut and the scheduled task can both start AeroCtl; don't pop up the window then.
			if (DateTime.UtcNow - this.startTime > TimeSpan.FromSeconds(45))
				this.showWindow();
		});

		AeroLog.Write($"AeroCtl started ({this.title} {Version})");

		// Create aero and controller.
		this.aero = new Aero();
		this.controller = new AeroController(this.aero);
		this.controller.Load();
		this.controller.ApplyPowerPlan();

		// Record which firmware features this laptop supports (read-only, once per version).
		_ = FirmwareReport.WriteOnceAsync(this.aero);

		// Create background update task.
		this.updateTask = this.Dispatcher.InvokeAsync(() => this.updateLoop(this.cancellationTokenSource.Token), DispatcherPriority.Normal).Task;

		// Get app icon.
		Icon ico;
		using (Stream stream = typeof(App).Assembly.GetManifestResourceStream("AeroCtl.UI.Main.ico"))
		{
			ico = new Icon(stream!);
		}

		this.logoIcon = ico;

		// AeroCtl runs as administrator, and Windows blocks messages from the (non-admin) taskbar to admin apps
		// unless they opt in. Without this, the taskbar's "I've (re)started, add your icons again" message never
		// arrives, so the icon is lost if AeroCtl starts before the taskbar (at sign-in) or the taskbar restarts.
		ChangeWindowMessageFilter(RegisterWindowMessage("TaskbarCreated"), 1);

		// Create tray icon: left click opens the window, right click shows a menu. It's only shown once the taskbar
		// exists (see showTrayIconWhenTaskbarReady).
		this.trayIcon = new NotifyIcon
		{
			Icon = ico,
			Text = this.title,
			Visible = false,
			ContextMenuStrip = this.createTrayMenu(),
		};
		this.showTrayIconWhenTaskbarReady();

		this.trayIcon.MouseClick += (_, me) =>
		{
			if (me.Button == MouseButtons.Left)
				this.showWindow();
		};

		// Let the user know when game mode switches on or off.
		this.controller.GameModeChanged += (_, message) =>
		{
			this.trayIcon?.ShowBalloonTip(notificationTimeout, this.title, message, ToolTipIcon.Info);
		};
		this.controller.Notice += (_, message) =>
		{
			this.trayIcon?.ShowBalloonTip(notificationTimeout, this.title, message, ToolTipIcon.Warning);
		};

		// Handle Fn key events.
		this.aero.Keyboard.FnKeyPressed += (_, e2) => { this.Dispatcher.InvokeAsync(() => this.handleFnKey(e2)); };
		this.startGigabyteEvents();
		this.aero.Touchpad.EnabledChanged += (_, _) => { this.Dispatcher.InvokeAsync(() => this.onTouchpadEnabledChanged().AsTask()); };

		// To re-apply fan profile after wake up:
		SystemEvents.SessionSwitch += this.onSessionSwitch;
		SystemEvents.PowerModeChanged += this.onPowerModeChanged;

		if (!this.controller.StartMinimized || Debugger.IsAttached)
		{
			// Show window if 'start minimized' isn't active.
			this.showWindow();
		}
	}

	private async Task handleFnKey(FnKeyEventArgs e)
	{
		bool popups = this.controller.FnKeyPopups;
		switch (e.Key)
		{
			case FnKey.IncreaseBrightness:
			case FnKey.DecreaseBrightness:
			{
				int step = e.Key == FnKey.IncreaseBrightness ? 10 : -10;
				int brightness = Math.Clamp(this.aero.Display.Brightness + step, 0, 100);
				this.aero.Display.Brightness = brightness;
				if (popups)
					this.showOsd(new OsdMessage("brightness", "Brightness", $"{brightness}%", Level: brightness / 100.0));
				else
					await WindowsOsd.ShowBrightnessAsync();
				break;
			}

			case FnKey.KeyboardBacklight:
				await this.onKeyboardBacklight(e.Value);
				break;

			case FnKey.ToggleFan:
			{
				FanProfile fanProfile = this.controller.FanProfileAlt;
				this.controller.FanProfileAlt = this.controller.FanProfile;
				this.controller.FanProfile = fanProfile;

				if (popups)
					this.showOsd(new OsdMessage("fan", "Fans", AeroController.FanProfileName(fanProfile)));
				else
					this.trayIcon.ShowBalloonTip(notificationTimeout, this.title, $"Fan profile switched to \"{AeroController.FanProfileName(fanProfile)}\".", ToolTipIcon.Info);
				break;
			}

			case FnKey.ToggleWifi:
			{
				bool? currentState = await this.aero.GetWifiEnabledAsync();
				if (currentState == null)
				{
					this.trayIcon.ShowBalloonTip(notificationTimeout, this.title, "Could not determine Wi-Fi state.", ToolTipIcon.Warning);
				}
				else
				{
					bool newState = !currentState.Value;
					await this.aero.SetWifiEnabledAsync(newState);
					if (popups)
						this.showOsd(new OsdMessage("wifi", "Wi-Fi", newState ? "On" : "Off", Off: !newState));
					else
						this.trayIcon.ShowBalloonTip(notificationTimeout, this.title, $"Wi-Fi {(newState ? "enabled" : "disabled")}.", ToolTipIcon.Info);
				}

				break;
			}

			case FnKey.ToggleCamera:
			{
				bool current = this.controller.CameraEnabled ?? await this.aero.GetCameraEnabledAsync();
				this.controller.CameraEnabled = !current;
				if (popups)
					this.showOsd(new OsdMessage("camera", "Camera", !current ? "On" : "Off", Off: current));
				break;
			}

			case FnKey.ToggleScreen:
				await this.aero.Display.ToggleScreenAsync();
				break;

			case FnKey.Unknown:
				// Note keys AeroCtl doesn't know yet (once each), to learn what other models send.
				if (this.loggedKeys.Add($"key {e.Value:X8}"))
					AeroLog.Write($"Fn key report 0x{e.Value:X8} (not used by AeroCtl)");
				break;

				//case FnKey.ToggleTouchpad:
				//	bool touchPad = !await this.aero.Touchpad.GetEnabledAsync();
				//	await this.aero.Touchpad.SetEnabledAsync(touchPad);
				//	this.trayIcon.ShowBalloonTip(notificationTimeout, this.title, $"Touchpad {(touchPad ? "enabled" : "disabled")}.", ToolTipIcon.Info);
				//	break;
		}
	}

	/// <summary>
	/// Fn + Space: the keyboard switched its backlight (heard from the keyboard itself or from Gigabyte's WMI event,
	/// sometimes both).
	/// </summary>
	private async Task onKeyboardBacklight(int level)
	{
		DateTime now = DateTime.UtcNow;
		if (level == this.lastBacklight.Level && now - this.lastBacklight.At < TimeSpan.FromMilliseconds(700))
			return;
		this.lastBacklight = (level, now);

		level = await this.controller.KeyboardBacklightKeyAsync(level);
		AeroLog.Write($"Keyboard backlight {AeroController.KeyboardBrightnessChoices[level].Label.ToLowerInvariant()} (Fn + Space)");
		if (this.controller.FnKeyPopups)
		{
			this.showOsd(new OsdMessage("keyboard", "Keyboard backlight", AeroController.KeyboardBrightnessChoices[level].Label,
				Steps: 2, Step: level, Off: level == 0));
		}
	}

	/// <summary>
	/// Listens to Gigabyte's ACPI WMI event, which some models use for the Fn keys (Gigabyte's own on-screen display
	/// listens to it too). Not every laptop has it.
	/// </summary>
	private void startGigabyteEvents()
	{
		try
		{
			ManagementScope scope = new(@"root\WMI");
			this.gigabyteEvents = new ManagementEventWatcher(scope, new WqlEventQuery("SELECT * FROM GB_WMIACPI_Event"));
			this.gigabyteEvents.EventArrived += (_, ev) =>
			{
				if (ev.NewEvent?["EventDetail"] is byte[] { Length: >= 4 } detail)
					this.Dispatcher.InvokeAsync(() => this.onGigabyteEvent(detail));
			};
			this.gigabyteEvents.Start();
		}
		catch (Exception ex)
		{
			this.gigabyteEvents?.Dispose();
			this.gigabyteEvents = null;
			Debug.WriteLine($"Gigabyte WMI events not available: {ex.Message}");
		}
	}

	private async Task onGigabyteEvent(byte[] detail)
	{
		// As Gigabyte's on-screen display reads it: detail[1] says what changed, detail[0] the new value.
		if (detail[1] == 0 && detail[0] <= 2)
		{
			await this.onKeyboardBacklight(detail[0]);
			return;
		}

		// Others (screen brightness, fans) come from the keyboard too; note them once, to learn what other models send.
		string key = "wmi " + BitConverter.ToString(detail, 0, 4);
		if (this.loggedKeys.Add(key))
			AeroLog.Write($"Gigabyte WMI event {BitConverter.ToString(detail, 0, 4)} (not used by AeroCtl)");
	}

	/// <summary>
	/// Shows the Fn key pop-up.
	/// </summary>
	private void showOsd(OsdMessage message)
	{
		try
		{
			if (this.osd == null)
			{
				this.osd = new OsdWindow();
				if (ReferenceEquals(this.MainWindow, this.osd))
					this.MainWindow = null;
			}

			this.osd.ShowMessage(message);
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"Pop-up failed: {ex.Message}");
		}
	}

	private async ValueTask onTouchpadEnabledChanged()
	{
		bool touchPad = await this.aero.Touchpad.GetEnabledAsync();
		if (this.controller.FnKeyPopups)
			this.showOsd(new OsdMessage("touchpad", "Touchpad", touchPad ? "On" : "Off", Off: !touchPad));
		else
			this.trayIcon.ShowBalloonTip(notificationTimeout, this.title, $"Touchpad {(touchPad ? "enabled" : "disabled")}.", ToolTipIcon.Info);
	}

	private void showWindow()
	{
		lock (this.windowLock)
		{
			if (this.window == null)
			{
				// Create window if it doesn't exist.
				this.window = new MainWindow(this.controller);

				// Register close handler to set window back to null.
				this.window.Closed += (_, _) =>
				{
					lock (this.windowLock)
					{
						this.window = null;
					}

					// The first time, explain where AeroCtl went.
					if (!ExitRequested && !AeroSettings.Default.TrayHintShown && this.trayIcon != null)
					{
						this.trayIcon.ShowBalloonTip(notificationTimeout, this.title,
							"AeroCtl is still running here. Right-click this icon to exit.", ToolTipIcon.Info);
						AeroSettings.Default.TrayHintShown = true;
						AeroSettings.Save();
					}
				};
			}

			// Show window, restore if minimized and bring it to the front.
			this.window.Show();
			this.window.WindowState = WindowState.Normal;
			this.window.Activate();
			this.window.Topmost = true;
			this.window.Topmost = false;
			this.window.Focus();
		}
	}

	private async Task shutdownAsync()
	{
		ExitRequested = true;

		// Cancel.
		this.cancellationTokenSource.Cancel();

		// Wait for aero update task to stop.
		try
		{
			await this.updateTask;
		}
		catch (OperationCanceledException)
		{
		}
		finally
		{
			lock (this.windowLock)
				this.window?.Close();

			// Remove tray icon.
			this.trayIcon.Dispose();
			this.trayRenderer.Dispose();

			bool resetFans = FanProfiles.IsSoftware(this.controller.FanProfile);

			// Unregister events (probably not necessary but whatever).
			try
			{
				this.gigabyteEvents?.Stop();
				this.gigabyteEvents?.Dispose();
			}
			catch (Exception)
			{
				// Ignore.
			}

			this.osd?.Close();
			SystemEvents.SessionSwitch -= this.onSessionSwitch;
			SystemEvents.PowerModeChanged -= this.onPowerModeChanged;

			// Close controller.
			await this.controller.DisposeAsync();

			// Reset fan profile to normal so the laptop doesn't melt.
			if (resetFans)
				await this.aero.Fans.SetNormalAsync();

			// Close aero.
			this.aero.Dispose();

			this.messenger?.Dispose();
		}
	}

	protected override void OnExit(ExitEventArgs e)
	{
		if (this.controller != null)
		{
			SynchronizationContext.SetSynchronizationContext(null);
			this.shutdownAsync().Wait();
		}

		this.singleInstanceMutex?.Dispose();
		base.OnExit(e);
	}

	private async Task updateLoop(CancellationToken token)
	{
		bool first = true;

		await Task.Yield();
		try
		{
			Stopwatch watch = new();
			for (; ; )
			{
				watch.Restart();
				int interval = 1000;
				UpdateMode mode;

				if (first)
				{
					mode = UpdateMode.Full;
					first = false;
				}
				else if (this.controller.FanProfileInvalid || (this.window != null && this.window.WindowState != WindowState.Minimized))
				{
					mode = UpdateMode.Normal;
				}
				else
				{
					// Keep temperatures fresh for the software fan and while gaming.
					bool busy = FanProfiles.IsSoftware(this.controller.EffectiveFanProfile) || this.controller.GameModeActive;
					interval = busy ? 1000 : 2000;
					mode = UpdateMode.Light;
				}

				await this.controller.UpdateAsync(mode);

				string trayText = this.controller.TrayText;
				if (trayText != this.lastTrayText && this.trayIcon != null)
				{
					this.trayIcon.Text = trayText;
					this.lastTrayText = trayText;
				}

				this.updateTrayIcon();

				double elapsed = watch.Elapsed.TotalMilliseconds;
				Debug.WriteLine($"Aero data updated in {elapsed:F1} ms");

				int pauseFor = (int)(interval - elapsed);
				if (pauseFor > 0)
					await Task.Delay(pauseFor, token);
			}
		}
		catch (OperationCanceledException)
		{
			return;
		}
		catch (Exception ex)
		{
			StringBuilder str = new();
			str.AppendLine($"An error occurred while trying to update AERO information. Your model might not be supported (yet). Would you like to open the project's issue page?");
			str.AppendLine();
			str.AppendLine("Exception details:");
			str.Append(ex.ToString());
			if (System.Windows.MessageBox.Show(str.ToString(), "Error", MessageBoxButton.YesNo, MessageBoxImage.Error) == MessageBoxResult.Yes)
			{
				Process.Start(new ProcessStartInfo("https://gitlab.com/wtwrp/aeroctl/issues")
				{
					UseShellExecute = true
				});
			}

			throw;
		}
		finally
		{
			this.Shutdown();
		}
	}

	private void onSessionSwitch(object sender, SessionSwitchEventArgs e)
	{
		// Re-apply fan profile after someone logs in or out (when the laptop comes 
		// back from sleep) because it will default to 'Normal' otherwise.
		if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.SessionLock)
		{
			this.controller.FanProfileInvalid = true;
			this.controller.InvalidateKeyboard();
		}
	}

	private void onPowerModeChanged(object sender, PowerModeChangedEventArgs e)
	{
		// Re-apply fan-profile (and GPU Turbo) after resume from sleep or hibernation.
		if (e.Mode == PowerModes.Resume)
		{
			this.controller.FanProfileInvalid = true;
			this.controller.InvalidateKeyboard();
			this.controller.InvalidateGpuTurbo();
		}
	}

	/// <summary>
	/// Shows the logo or live temperatures in the tray, as chosen in the settings.
	/// </summary>
	private void updateTrayIcon()
	{
		if (this.trayIcon == null)
			return;

		int mode = this.controller.TrayIconMode;
		if (mode == 0)
		{
			if (!this.trayShowsLogo)
			{
				this.trayIcon.Icon = this.logoIcon;
				this.trayShowsLogo = true;
				this.trayRenderer.Reset();
			}

			return;
		}

		int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
		Icon icon = this.trayRenderer.Render(mode, this.controller.CpuTemperature, this.controller.GpuTemperature, size);
		if (icon != null)
		{
			this.trayIcon.Icon = icon;
			this.trayShowsLogo = false;
		}
	}

	/// <summary>
	/// Quits AeroCtl (from the tray menu or the window).
	/// </summary>
	public void ExitApp()
	{
		ExitRequested = true;
		this.Shutdown();
	}

	#region Tray menu

	private ContextMenuStrip createTrayMenu()
	{
		ContextMenuStrip menu = new();

		ToolStripMenuItem open = new("Open AeroCtl", null, (_, _) => this.showWindow());
		open.Font = new Font(open.Font, System.Drawing.FontStyle.Bold);

		this.gameModeMenuItem = new ToolStripMenuItem("Auto game mode", null, (_, _) => this.controller.AutoGameMode = !this.controller.AutoGameMode);

		this.fanMenuItem = new ToolStripMenuItem("Fan profile");
		foreach (EnumerationExtension.EnumerationMember choice in AeroController.FanProfileChoices)
		{
			FanProfile p = (FanProfile)choice.Value;
			ToolStripMenuItem item = new(choice.Description) { Tag = p };
			item.Click += (_, _) => this.controller.FanProfile = p;
			this.fanMenuItem.DropDownItems.Add(item);
		}

		ToolStripMenuItem exit = new("Exit AeroCtl", null, (_, _) => this.ExitApp());

		menu.Items.AddRange([open, new ToolStripSeparator(), this.gameModeMenuItem, this.fanMenuItem, new ToolStripSeparator(), exit]);

		menu.Opening += (_, _) =>
		{
			this.gameModeMenuItem.Checked = this.controller.AutoGameMode;
			foreach (ToolStripMenuItem item in this.fanMenuItem.DropDownItems.OfType<ToolStripMenuItem>())
				item.Checked = item.Tag is FanProfile p && p == this.controller.FanProfile;
		};

		applyMenuTheme(menu, this.fanMenuItem);
		ThemeManager.ThemeChanged += (_, _) => applyMenuTheme(menu, this.fanMenuItem);

		return menu;
	}

	private static readonly Color menuBack = Color.FromArgb(0x2B, 0x2D, 0x31);
	private static readonly Color menuFore = Color.FromArgb(0xE8, 0xE9, 0xEB);
	private static readonly Color menuHover = Color.FromArgb(0x3A, 0x3E, 0x44);
	private static readonly Color menuBorder = Color.FromArgb(0x45, 0x49, 0x50);
	private static readonly Color menuAccent = Color.FromArgb(0x7D, 0xB8, 0xFF);

	private static void applyMenuTheme(ContextMenuStrip menu, ToolStripMenuItem subMenu)
	{
		bool dark = ThemeManager.IsDark;
		ToolStripRenderer renderer = dark ? new DarkMenuRenderer() : new ToolStripProfessionalRenderer();

		foreach (ToolStrip strip in new ToolStrip[] { menu, subMenu.DropDown })
		{
			strip.Renderer = renderer;
			strip.BackColor = dark ? menuBack : System.Drawing.SystemColors.Menu;
			strip.ForeColor = dark ? menuFore : System.Drawing.SystemColors.MenuText;
		}
	}

	private sealed class DarkMenuRenderer() : ToolStripProfessionalRenderer(new DarkMenuColors())
	{
		protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
		{
			e.TextColor = e.Item.Enabled ? menuFore : Color.Gray;
			base.OnRenderItemText(e);
		}

		protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
		{
			e.ArrowColor = menuFore;
			base.OnRenderArrow(e);
		}

		protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
		{
			Rectangle r = e.ImageRectangle;
			e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
			using Pen pen = new(menuAccent, 2f);
			e.Graphics.DrawLines(pen, new PointF[]
			{
				new(r.Left + r.Width * 0.22f, r.Top + r.Height * 0.52f),
				new(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.72f),
				new(r.Left + r.Width * 0.80f, r.Top + r.Height * 0.30f),
			});
		}
	}

	private sealed class DarkMenuColors : ProfessionalColorTable
	{
		public override Color ToolStripDropDownBackground => menuBack;
		public override Color ImageMarginGradientBegin => menuBack;
		public override Color ImageMarginGradientMiddle => menuBack;
		public override Color ImageMarginGradientEnd => menuBack;
		public override Color MenuBorder => menuBorder;
		public override Color MenuItemBorder => menuHover;
		public override Color MenuItemSelected => menuHover;
		public override Color MenuItemSelectedGradientBegin => menuHover;
		public override Color MenuItemSelectedGradientEnd => menuHover;
		public override Color MenuItemPressedGradientBegin => menuHover;
		public override Color MenuItemPressedGradientEnd => menuHover;
		public override Color CheckBackground => menuBack;
		public override Color CheckSelectedBackground => menuHover;
		public override Color CheckPressedBackground => menuHover;
		public override Color SeparatorDark => menuBorder;
		public override Color SeparatorLight => menuBack;
	}

	#endregion

	#region Single instance

	private static bool isElevated()
	{
		using WindowsIdentity identity = WindowsIdentity.GetCurrent();
		return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
	}

	/// <summary>
	/// Hidden message-only window that other copies of AeroCtl post a "show window" message to.
	/// </summary>
	private sealed class Messenger : NativeWindow, IDisposable
	{
		private readonly Action onShow;

		public Messenger(Action onShow)
		{
			this.onShow = onShow;
			this.CreateHandle(new CreateParams { Caption = messengerName, Parent = hwndMessage });

			// Allow copies started without admin rights (e.g. from the taskbar) to send the message.
			ChangeWindowMessageFilterEx(this.Handle, showMessage, 1, IntPtr.Zero);
		}

		protected override void WndProc(ref Message m)
		{
			if ((uint)m.Msg == showMessage)
			{
				this.onShow();
				return;
			}

			base.WndProc(ref m);
		}

		public void Dispose() => this.DestroyHandle();
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern uint RegisterWindowMessage(string message);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string windowName);

	[DllImport("user32.dll")]
	private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

	[DllImport("user32.dll")]
	private static extern bool AllowSetForegroundWindow(int processId);

	[DllImport("user32.dll")]
	private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr changeFilterStruct);

	[DllImport("user32.dll")]
	private static extern bool ChangeWindowMessageFilter(uint msg, uint flag);

	/// <summary>
	/// Shows the tray icon once the taskbar exists. At sign-in AeroCtl can start a few seconds before the taskbar,
	/// and an icon added then is silently lost.
	/// </summary>
	private void showTrayIconWhenTaskbarReady()
	{
		static bool taskbarReady() =>
			FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null) != IntPtr.Zero &&
			FindWindowEx(FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null), IntPtr.Zero, "TrayNotifyWnd", null) != IntPtr.Zero;

		if (taskbarReady())
		{
			this.trayIcon.Visible = true;
			return;
		}

		AeroLog.Write("Taskbar not ready yet, waiting to add the tray icon");
		DateTime start = DateTime.UtcNow;
		bool seen = false;
		System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
		timer.Tick += (_, _) =>
		{
			bool ready = taskbarReady();
			// Give the taskbar a moment after it appears before adding the icon.
			if ((ready && seen) || DateTime.UtcNow - start > TimeSpan.FromMinutes(3))
			{
				timer.Stop();
				if (this.trayIcon != null)
				{
					this.trayIcon.Visible = true;
					AeroLog.Write("Tray icon added");
				}
			}

			seen = ready;
		};
		timer.Start();
	}

	#endregion

	#region Preview

	/// <summary>
	/// --render-ui &lt;file.png&gt; [--theme Light] [--expand] [--window fanconfig] [--work-height 1040] [--width 1580]:
	/// draws a window into a PNG
	/// without touching the hardware, then exits.
	/// </summary>
	private void renderUi(string[] args, int index)
	{
		string arg(string name)
		{
			int i = Array.IndexOf(args, name);
			return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
		}

		string path = index + 1 < args.Length ? args[index + 1] : "aeroctl-ui.png";
		if (arg("--theme") is string theme)
			ThemeManager.Apply(theme);

		if (args.Contains("--tray"))
		{
			// Sheet of tray icons at the usual tray sizes, on a dark and a light taskbar.
			int[] sizes = [16, 20, 24, 32, 40];
			(int mode, double cpu, double gpu)[] samples = [(1, 52, 0), (1, 71, 63), (1, 91, 88), (2, 84, 79), (3, 45, 0), (4, 97, 87)];
			int cell = 48;
			using Bitmap sheet = new(cell * samples.Length + 8, cell * sizes.Length * 2 + 8);
			using (Graphics g = Graphics.FromImage(sheet))
			{
				g.Clear(Color.FromArgb(32, 32, 36));
				g.FillRectangle(new SolidBrush(Color.FromArgb(238, 238, 242)), 0, sheet.Height / 2, sheet.Width, sheet.Height / 2);
				for (int half = 0; half < 2; ++half)
				{
					for (int row = 0; row < sizes.Length; ++row)
					{
						for (int col = 0; col < samples.Length; ++col)
						{
							using TrayIconRenderer r = new();
							using Icon icon = r.Render(samples[col].mode, samples[col].cpu, samples[col].gpu, sizes[row]);
							using Bitmap b = icon.ToBitmap();
							g.DrawImage(b, 4 + col * cell + (cell - sizes[row]) / 2, 4 + (half * sizes.Length + row) * cell + (cell - sizes[row]) / 2);
						}
					}
				}
			}

			sheet.Save(path, System.Drawing.Imaging.ImageFormat.Png);
			ExitRequested = true;
			this.Shutdown();
			return;
		}

		AeroController previewController = new(new Aero());
		previewController.Load();

		Window w = arg("--window") switch
		{
			"fanconfig" => new FanConfigEditor(new FanConfig(previewController.CustomFanConfig1)),
			_ => new MainWindow(previewController),
		};

		w.WindowStartupLocation = WindowStartupLocation.Manual;
		w.Left = -32000;
		w.Top = 0;
		w.ShowActivated = false;
		w.ShowInTaskbar = false;
		if (w is MainWindow mw)
		{
			w.MaxHeight = double.PositiveInfinity;
			w.SizeToContent = SizeToContent.Height;

			// --work-height 1040: lay the window out for a screen that tall (1040 = 1080p minus the taskbar).
			mw.WorkAreaHeightOverride = arg("--work-height") is string wh &&
			                            double.TryParse(wh, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double h)
				? h
				: double.PositiveInfinity;
			if (arg("--width") is string ww && double.TryParse(ww, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double width))
				w.Width = width;
		}

		w.Show();

		if (args.Contains("--expand"))
		{
			foreach (System.Windows.Controls.Expander x in findChildren<System.Windows.Controls.Expander>(w))
				x.IsExpanded = true;
		}

		this.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
		{
			try
			{
				w.UpdateLayout();

				// Draw the whole scrollable content (the window itself is limited to the screen height).
				FrameworkElement root = (FrameworkElement)w.Content;
				if (w.FindName("MainScroll") is System.Windows.Controls.ScrollViewer { Content: FrameworkElement content })
					root = content;
				double width = root.ActualWidth, height = root.ActualHeight;
				const double scale = 1.25;

				System.Windows.Media.Imaging.RenderTargetBitmap bmp = new(
					(int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale), 96 * scale, 96 * scale,
					System.Windows.Media.PixelFormats.Pbgra32);

				System.Windows.Media.DrawingVisual visual = new();
				using (System.Windows.Media.DrawingContext dc = visual.RenderOpen())
				{
					dc.DrawRectangle((System.Windows.Media.Brush)this.FindResource("Theme.Background"), null, new Rect(0, 0, width, height));
					dc.DrawRectangle(new System.Windows.Media.VisualBrush(root), null, new Rect(0, 0, width, height));
				}

				bmp.Render(visual);

				System.Windows.Media.Imaging.PngBitmapEncoder png = new();
				png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
				using FileStream fs = File.Create(path);
				png.Save(fs);
			}
			catch (Exception ex)
			{
				File.WriteAllText(path + ".error.txt", ex.ToString());
			}
			finally
			{
				ExitRequested = true;
				w.Close();
				this.Shutdown();
			}
		});
	}

	private static System.Collections.Generic.IEnumerable<T> findChildren<T>(DependencyObject parent) where T : DependencyObject
	{
		foreach (object child in LogicalTreeHelper.GetChildren(parent))
		{
			if (child is not DependencyObject d)
				continue;

			if (d is T t)
				yield return t;

			foreach (T inner in findChildren<T>(d))
				yield return inner;
		}
	}

	#endregion
}
