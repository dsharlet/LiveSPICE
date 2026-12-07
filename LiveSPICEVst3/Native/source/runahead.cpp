#include "runahead.h"

#include <algorithm>
#include <chrono>

#if defined(__APPLE__)
#include <AudioToolbox/AudioWorkInterval.h>
#include <dispatch/dispatch.h>
#include <mach/mach.h>
#include <mach/mach_time.h>
#include <mach/thread_policy.h>
#elif defined(_WIN32)
#include <windows.h>
#else
#include <pthread.h>
#include <semaphore.h>
#include <time.h>
#endif

namespace LiveSPICE {

// A counting semaphore whose signal is safe to call from a real time thread.
class Semaphore
{
public:
#if defined(__APPLE__)
	Semaphore () : s (dispatch_semaphore_create (0)) {}
	~Semaphore () { dispatch_release (s); }
	void signal () { dispatch_semaphore_signal (s); }
	void wait (int ms) { dispatch_semaphore_wait (s, dispatch_time (DISPATCH_TIME_NOW, static_cast<int64_t> (ms) * 1000000)); }

private:
	dispatch_semaphore_t s;
#elif defined(_WIN32)
	Semaphore () : s (CreateSemaphoreW (nullptr, 0, 0x7fffffff, nullptr)) {}
	~Semaphore () { CloseHandle (s); }
	void signal () { ReleaseSemaphore (s, 1, nullptr); }
	void wait (int ms) { WaitForSingleObject (s, static_cast<DWORD> (ms)); }

private:
	HANDLE s;
#else
	Semaphore () { sem_init (&s, 0, 0); }
	~Semaphore () { sem_destroy (&s); }
	void signal () { sem_post (&s); }
	void wait (int ms)
	{
		timespec t;
		clock_gettime (CLOCK_REALTIME, &t);
		t.tv_nsec += static_cast<long> (ms % 1000) * 1000000;
		t.tv_sec += ms / 1000 + t.tv_nsec / 1000000000;
		t.tv_nsec %= 1000000000;
		sem_timedwait (&s, &t);
	}

private:
	sem_t s;
#endif
};

void signalSemaphore (Semaphore& semaphore) { semaphore.signal (); }

namespace {

// Give the calling thread real time priority, like an audio thread. periodMs is how often it runs.
void makeRealtime (double periodMs)
{
#if defined(__APPLE__)
	mach_timebase_info_data_t timebase;
	mach_timebase_info (&timebase);
	auto ticks = [&] (double ms) { return static_cast<uint32_t> (ms * 1e6 * timebase.denom / timebase.numer); };
	thread_time_constraint_policy_data_t policy;
	policy.period = ticks (periodMs);
	policy.computation = ticks (std::min (periodMs * 0.5, 10.0));
	policy.constraint = ticks (periodMs);
	policy.preemptible = 1;
	thread_policy_set (mach_thread_self (), THREAD_TIME_CONSTRAINT_POLICY, reinterpret_cast<thread_policy_t> (&policy),
	                   THREAD_TIME_CONSTRAINT_POLICY_COUNT);
#elif defined(_WIN32)
	(void)periodMs;
	SetThreadPriority (GetCurrentThread (), THREAD_PRIORITY_TIME_CRITICAL);
#else
	(void)periodMs;
	sched_param param {};
	param.sched_priority = 70;
	// This fails without permission, then the thread keeps its normal priority.
	pthread_setschedparam (pthread_self (), SCHED_FIFO, &param);
#endif
}

uint64_t nextPowerOf2 (uint64_t x)
{
	uint64_t p = 1;
	while (p < x)
		p <<= 1;
	return p;
}

} // namespace

RunAhead::RunAhead (int latency, int maxBlock, double sampleRate, ProcessFn process, BeforeFn before)
: latency_ (latency), maxBlock_ (std::max (1, maxBlock)), sampleRate_ (sampleRate), process_ (std::move (process)),
  before_ (std::move (before)), wake_ (new Semaphore ())
{
	// Room for the latency and a few blocks, so the worker can fall behind by a lot before input is overwritten.
	uint64_t capacity = nextPowerOf2 (4 * static_cast<uint64_t> (latency_ + maxBlock_) + 4096);
	mask_ = capacity - 1;
	input_.assign (capacity, 0.0);
	output_.assign (capacity, 0.0);
	worker_ = std::thread ([this] { run (); });
}

RunAhead::~RunAhead ()
{
	stop_.store (true);
	wake_->signal ();
	if (worker_.joinable ())
		worker_.join ();
}

void RunAhead::run ()
{
	makeRealtime (1000.0 * maxBlock_ / sampleRate_);
#if defined(__APPLE__)
	// Tell the system about the deadlines of this thread (an audio work interval), so it runs it on a fast core at
	// a high enough clock speed. Without this, a thread that sleeps between blocks can be run several times slower.
	os_workgroup_interval_t workgroup = nullptr;
	os_workgroup_join_token_s joinToken;
	mach_timebase_info_data_t timebase;
	mach_timebase_info (&timebase);
	if (__builtin_available (macOS 11.0, *))
	{
		workgroup = AudioWorkIntervalCreate ("LiveSPICE", OS_CLOCK_MACH_ABSOLUTE_TIME, nullptr);
		if (workgroup && os_workgroup_join (workgroup, &joinToken) != 0)
		{
			os_release (workgroup);
			workgroup = nullptr;
		}
	}
#endif
	std::vector<double> in (maxBlock_), out (maxBlock_);
	const uint64_t capacity = mask_ + 1;
	while (!stop_.load ())
	{
		wake_->wait (100);
		while (!stop_.load ())
		{
			uint64_t w = written_.load (std::memory_order_acquire);
			uint64_t p = produced_.load (std::memory_order_relaxed);
			if (w == p)
				break;
			if (w - p > capacity - 2 * static_cast<uint64_t> (maxBlock_))
			{
				// Fell so far behind that the input is being overwritten: drop the backlog (output silence for it).
				for (uint64_t k = p; k < w; ++k)
					output_[k & mask_] = 0;
				produced_.store (w, std::memory_order_release);
				continue;
			}
			int n = static_cast<int> (std::min<uint64_t> (w - p, maxBlock_));
			for (int i = 0; i < n; ++i)
				in[i] = input_[(p + i) & mask_];
			if (before_)
				before_ ();
#if defined(__APPLE__)
			bool interval = false;
			if (workgroup)
			{
				// The deadline for this chunk: when the host will need it, the latency after it was written.
				uint64_t now = mach_absolute_time ();
				double seconds = static_cast<double> (latency_) / sampleRate_;
				uint64_t deadline = now + static_cast<uint64_t> (seconds * 1e9 * timebase.denom / timebase.numer);
				interval = os_workgroup_interval_start (workgroup, now, deadline, nullptr) == 0;
			}
#endif
			process_ (in.data (), out.data (), n);
#if defined(__APPLE__)
			if (interval)
				(void)os_workgroup_interval_finish (workgroup, nullptr);
#endif
			for (int i = 0; i < n; ++i)
				output_[(p + i) & mask_] = out[i];
			produced_.store (p + n, std::memory_order_release);
		}
	}
#if defined(__APPLE__)
	if (workgroup)
	{
		os_workgroup_leave (workgroup, &joinToken);
		os_release (workgroup);
	}
#endif
}

} // namespace LiveSPICE
