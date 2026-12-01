// Copyright (c) 2026 SIL Global
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using SIL.LCModel.Infrastructure;
using SIL.LCModel.Infrastructure.Impl;
using SIL.LCModel.Utils;

namespace SIL.LCModel
{
	/// <summary>
	/// Reproduces the ways a peer of the shared XML backend stops seeing, or stops publishing,
	/// edits. Two caches in this process open one project with <see cref="BackendProviderType.kSharedXML"/>,
	/// standing in for FLEx and the Paratext plugin. Each test passes while the stall reproduces.
	/// </summary>
	[TestFixture]
	[NUnit.Framework.Category("SharedXmlStallRepro")]
	public class SharedXMLBackendStallReproTests
	{
		private string m_baseDirectory;
		private ILcmDirectories m_directories;
		private readonly List<LcmCache> m_openCaches = new List<LcmCache>();

		[OneTimeSetUp]
		public void FixtureSetup()
		{
			m_baseDirectory = Path.Combine(Path.GetTempPath(), "SharedXmlRepro_" + Path.GetRandomFileName());
			Directory.CreateDirectory(m_baseDirectory);
			m_directories = new TestLcmDirectories(m_baseDirectory);
		}

		[OneTimeTearDown]
		public void FixtureTeardown()
		{
			try { Directory.Delete(m_baseDirectory, true); }
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }
		}

		[TearDown]
		public void TearDown()
		{
			// Dispose in reverse so the master, opened first, shuts down last and flushes the log.
			for (int i = m_openCaches.Count - 1; i >= 0; i--)
				m_openCaches[i].Dispose();
			m_openCaches.Clear();
		}

		/// <summary>
		/// A peer reads other peers' commits only inside its own Commit; nothing pushes them.
		/// Only the master writes the .fwdata file, so a non-master's edit waits for the master to save.
		/// </summary>
		[Test]
		public void ForeignEdit_IsInvisibleAndUnwritten_UntilTheOtherPeerSaves()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata, new FakeLcmUI());
			LcmCache peer = Open(fwdata, new FakeLcmUI());

			Guid entryGuid = CreateEntry(peer, "made-by-peer");
			Save(peer);

			Assert.That(master.ServiceLocator.ObjectRepository.IsValidObjectId(entryGuid), Is.False,
				"The master has not saved, so it has not read the peer's commit.");
			Thread.Sleep(2000);
			Assert.That(File.ReadAllText(fwdata), Does.Not.Contain(entryGuid.ToString()),
				"Only the master writes the file; the peer's commit sits in the shared log.");

			Save(master);

			Assert.That(master.ServiceLocator.ObjectRepository.IsValidObjectId(entryGuid), Is.True);
			Assert.That(WaitFor(() => File.ReadAllText(fwdata).Contains(entryGuid.ToString())), Is.True,
				"The master's save should write the peer's commit to the file.");
		}

		/// <summary>
		/// The autosave timer marshals through <see cref="ILcmUI.SynchronizeInvoke"/>, read once when the cache
		/// is built. If that target never runs what it is handed (a window whose thread no longer pumps), the
		/// peer never autosaves: its edits never reach the log and it never reads anyone else's.
		/// </summary>
		[Test]
		public void AutosaveTimer_BoundToTargetThatNeverRuns_NeverPublishesOrPulls()
		{
			string fwdata = CreateProject();
			var deadInvoke = new NeverRunsSynchronizeInvoke();
			LcmCache master = Open(fwdata, new FakeLcmUI { SynchronizeInvoke = deadInvoke, Idle = true });
			LcmCache peer = Open(fwdata, new FakeLcmUI());

			Guid fromPeer = CreateEntry(peer, "from-peer");
			Save(peer);
			Guid fromMaster = CreateEntry(master, "from-master");
			ExpireAutosaveThrottle(master);

			Thread.Sleep(4000);

			Assert.That(deadInvoke.QueuedCount, Is.GreaterThan(0), "The timer fired and handed the save to the target.");
			Assert.That(UndoStackManager(master).HasUnsavedChanges, Is.True, "The master never autosaved.");
			Assert.That(master.ServiceLocator.ObjectRepository.IsValidObjectId(fromPeer), Is.False,
				"The master never pulled the peer's edit.");
			Save(peer);
			Assert.That(peer.ServiceLocator.ObjectRepository.IsValidObjectId(fromMaster), Is.False,
				"The peer never sees the master's edit.");
			Assert.That(File.ReadAllText(fwdata), Does.Not.Contain(fromPeer.ToString()),
				"The file is never updated because the master never commits.");
		}

		/// <summary>
		/// Control for the test above: the same setup with a target that runs the save autosaves within seconds.
		/// </summary>
		[Test]
		public void AutosaveTimer_BoundToWorkingTarget_PublishesAndPulls()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata, new FakeLcmUI { SynchronizeInvoke = new RunsOnCallerSynchronizeInvoke(), Idle = true });
			LcmCache peer = Open(fwdata, new FakeLcmUI());

			Guid fromPeer = CreateEntry(peer, "from-peer");
			Save(peer);
			CreateEntry(master, "from-master");
			ExpireAutosaveThrottle(master);

			Assert.That(WaitFor(() => !UndoStackManager(master).HasUnsavedChanges), Is.True, "The master autosaved.");
			Assert.That(master.ServiceLocator.ObjectRepository.IsValidObjectId(fromPeer), Is.True,
				"Autosave pulled the peer's edit.");
		}

		/// <summary>
		/// A UI that reports the user as always active (HeadlessLcmUi in Motif, SilentLcmUI in liblcm) never passes
		/// the 2-second idle check, so it autosaves only on the 5-minute fallback.
		/// </summary>
		[Test]
		public void AutosaveTimer_UiAlwaysActive_WaitsForFiveMinuteFallback()
		{
			string fwdata = CreateProject();
			var ui = new FakeLcmUI { SynchronizeInvoke = new RunsOnCallerSynchronizeInvoke(), Idle = false };
			LcmCache master = Open(fwdata, ui);

			CreateEntry(master, "busy");
			SetLastSave(master, DateTime.Now - TimeSpan.FromSeconds(30));
			Thread.Sleep(4000);
			Assert.That(UndoStackManager(master).HasUnsavedChanges, Is.True,
				"30 seconds since the last save is not enough while the UI reports activity.");

			SetLastSave(master, DateTime.Now - TimeSpan.FromMinutes(6));
			Assert.That(WaitFor(() => !UndoStackManager(master).HasUnsavedChanges), Is.True,
				"The 5-minute fallback finally saves.");
		}

		/// <summary>
		/// When a commit finds a conflicting foreign change and the UI declines to revert (FwLcmUI returns false
		/// when the user clicks OK), the conflict stays pending and every later save returns before committing.
		/// The peer's unrelated edits then never reach the log.
		/// </summary>
		[Test]
		public void UnresolvedConflict_BlocksEveryLaterSave()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata, new FakeLcmUI());
			var peerUi = new FakeLcmUI { RevertOnConflict = false };
			LcmCache peer = Open(fwdata, peerUi);

			Guid shared = CreateEntry(master, "base");
			Save(master);
			Save(peer);
			SetResidue(master, shared, "master-value");
			SetResidue(peer, shared, "peer-value");
			Save(master);

			Guid unrelated = CreateEntry(peer, "unrelated");
			Save(peer);
			Save(peer);

			Assert.That(peerUi.ConflictCount, Is.GreaterThanOrEqualTo(1), "The peer saw a conflict.");
			Assert.That(UndoStackManager(peer).HasUnsavedChanges, Is.True, "The peer's edits stay unsaved.");
			Save(master);
			Assert.That(master.ServiceLocator.ObjectRepository.IsValidObjectId(unrelated), Is.False,
				"The peer's unrelated new entry never reaches the master.");
		}

		/// <summary>
		/// GetUnseenForeignChanges appends the accumulated newbies after every record instead of once, so a peer
		/// that is N commits behind receives the first commit's objects N times.
		/// </summary>
		[Test]
		public void GetUnseenForeignChanges_ReturnsDuplicates_WhenSeveralCommitsAreUnseen()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata, new FakeLcmUI());
			LcmCache peer = Open(fwdata, new FakeLcmUI());

			const int commits = 4;
			for (int i = 0; i < commits; i++)
			{
				CreateEntry(peer, "entry" + i);
				Save(peer);
			}

			var newbies = UnseenForeignNewbies(master);

			Assert.That(newbies.Select(n => n.Guid).Distinct().Count(), Is.EqualTo(commits));
			Assert.That(newbies.Count, Is.EqualTo(commits * (commits + 1) / 2),
				"Each record re-appends every newby seen so far: 1+2+...+N entries.");
		}

		/// <summary>
		/// Follows the duplicate list into reconciliation: the behind peer saves and must take in N new entries.
		/// Reports how long that took; a throw here is the duplicates breaking the reconciler.
		/// </summary>
		[Test]
		public void BehindPeer_Save_ReconcilesDuplicatedNewbies()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata, new FakeLcmUI());
			LcmCache peer = Open(fwdata, new FakeLcmUI());

			const int commits = 40;
			var guids = new List<Guid>();
			for (int i = 0; i < commits; i++)
			{
				guids.Add(CreateEntry(peer, "entry" + i));
				Save(peer);
			}

			var watch = Stopwatch.StartNew();
			Save(master);
			watch.Stop();
			TestContext.WriteLine($"Master caught up on {commits} commits in {watch.ElapsedMilliseconds} ms.");

			Assert.That(guids.All(g => master.ServiceLocator.ObjectRepository.IsValidObjectId(g)), Is.True);
		}

		private string CreateProject()
		{
			string name = "SharedRepro" + Guid.NewGuid().ToString("N").Substring(0, 8);
			return LcmCache.CreateNewLangProj(new DummyProgressDlg(), name, m_directories,
				new SingleThreadedSynchronizeInvoke());
		}

		private LcmCache Open(string fwdata, ILcmUI ui)
		{
			var cache = LcmCache.CreateCacheFromExistingData(new TestProjectId(BackendProviderType.kSharedXML, fwdata),
				"en", ui, m_directories, new LcmSettings(), new DummyProgressDlg());
			Assert.That(cache.ServiceLocator.GetInstance<IDataSetup>(), Is.InstanceOf<SharedXMLBackendProvider>());
			m_openCaches.Add(cache);
			return cache;
		}

		private static Guid CreateEntry(LcmCache cache, string residue)
		{
			Guid guid = Guid.Empty;
			NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
			{
				ILexEntry entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
				entry.LiftResidue = residue;
				guid = entry.Guid;
			});
			return guid;
		}

		private static void SetResidue(LcmCache cache, Guid guid, string residue)
		{
			NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
				((ILexEntry)cache.ServiceLocator.GetObject(guid)).LiftResidue = residue);
		}

		private static void Save(LcmCache cache) => UndoStackManager(cache).Save();

		private static IUndoStackManager UndoStackManager(LcmCache cache) =>
			cache.ServiceLocator.GetInstance<IUndoStackManager>();

		// SaveOnIdle refuses to run within 10 seconds of the last save; backdating it keeps the tests short.
		private static void ExpireAutosaveThrottle(LcmCache cache) => SetLastSave(cache, DateTime.MinValue);

		private static void SetLastSave(LcmCache cache, DateTime value)
		{
			FieldInfo field = typeof(UnitOfWorkService).GetField("m_lastSave", BindingFlags.Instance | BindingFlags.NonPublic);
			field.SetValue(UndoStackManager(cache), value);
		}

		private static List<ICmObjectSurrogate> UnseenForeignNewbies(LcmCache cache)
		{
			var provider = (SharedXMLBackendProvider)cache.ServiceLocator.GetInstance<IDataSetup>();
			const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
			var mutex = (SIL.Threading.GlobalMutex)typeof(SharedXMLBackendProvider).GetField("m_commitLogMutex", flags).GetValue(provider);
			var metadataFile = (System.IO.MemoryMappedFiles.MemoryMappedFile)typeof(SharedXMLBackendProvider)
				.GetField("m_commitLogMetadata", flags).GetValue(provider);
			using (mutex.Lock())
			using (var stream = metadataFile.CreateViewStream())
			{
				object metadata = typeof(SharedXMLBackendProvider)
					.GetMethod("GetMetadata", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { stream });
				var args = new object[] { metadata, null, null, null };
				typeof(SharedXMLBackendProvider).GetMethod("GetUnseenForeignChanges", flags).Invoke(provider, args);
				// The metadata is deliberately not saved back, so the log is left as it was.
				return (List<ICmObjectSurrogate>)args[1];
			}
		}

		private static bool WaitFor(Func<bool> condition, int timeoutMs = 8000)
		{
			var watch = Stopwatch.StartNew();
			while (watch.ElapsedMilliseconds < timeoutMs)
			{
				if (condition())
					return true;
				Thread.Sleep(100);
			}
			return condition();
		}

		/// <summary>An ILcmUI whose marshaling target, idle state, and conflict answer each test sets.</summary>
		private sealed class FakeLcmUI : ILcmUI
		{
			public ISynchronizeInvoke SynchronizeInvoke { get; set; } = new SingleThreadedSynchronizeInvoke();

			/// <summary>True reports no user activity; false reports activity right now, as a headless UI does.</summary>
			public bool Idle { get; set; }

			/// <summary>The answer to ConflictingSave: true reverts (Paratext plugin), false keeps the conflict (FLEx OK).</summary>
			public bool RevertOnConflict { get; set; } = true;

			public int ConflictCount { get; private set; }

			public DateTime LastActivityTime => Idle ? DateTime.MinValue : DateTime.Now;

			public bool ConflictingSave()
			{
				ConflictCount++;
				return RevertOnConflict;
			}

			public FileSelection ChooseFilesToUse() => FileSelection.OkKeepNewer;
			public bool RestoreLinkedFilesInProjectFolder() => true;
			public YesNoCancel CannotRestoreLinkedFilesToOriginalLocation() => YesNoCancel.OkYes;
			public void DisplayMessage(MessageType type, string message, string caption, string helpTopic) { }
			public void ReportException(Exception error, bool isLethal) { }
			public void ReportDuplicateGuids(string errorText) { }
			public void DisplayCircularRefBreakerReport(string msg, string caption) { }
			public bool Retry(string msg, string caption) => false;
			public bool OfferToRestore(string projectPath, string backupPath) => false;
		}

		/// <summary>
		/// Accepts work and never runs it, like a window handle whose thread has stopped pumping messages.
		/// </summary>
		private sealed class NeverRunsSynchronizeInvoke : ISynchronizeInvoke
		{
			private readonly ConcurrentQueue<Delegate> m_queued = new ConcurrentQueue<Delegate>();

			public int QueuedCount => m_queued.Count;

			public bool InvokeRequired => true;

			public IAsyncResult BeginInvoke(Delegate method, object[] args)
			{
				m_queued.Enqueue(method);
				return null;
			}

			public object EndInvoke(IAsyncResult result) => throw new NotSupportedException();

			public object Invoke(Delegate method, object[] args) => throw new NotSupportedException();
		}

		/// <summary>Runs the work on the calling (timer) thread, like a live UI target that returns promptly.</summary>
		private sealed class RunsOnCallerSynchronizeInvoke : ISynchronizeInvoke
		{
			public bool InvokeRequired => true;

			public IAsyncResult BeginInvoke(Delegate method, object[] args)
			{
				method.DynamicInvoke(args);
				return null;
			}

			public object EndInvoke(IAsyncResult result) => null;

			public object Invoke(Delegate method, object[] args) => method.DynamicInvoke(args);
		}
	}
}
