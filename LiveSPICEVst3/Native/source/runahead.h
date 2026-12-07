// Runs the simulation on a worker thread, ahead of the host's audio thread, with a fixed latency.
//
// The host's audio thread only copies samples to and from lock-free ring buffers, it never runs managed code. So
// anything that delays the managed code (garbage collection pauses, which stop all threads running managed code,
// or a slow block while a new circuit is swapped in) only delays the worker, and doesn't cause a dropout as long as
// the worker catches up within the latency.

#pragma once

#include <atomic>
#include <cstdint>
#include <functional>
#include <memory>
#include <thread>
#include <vector>

namespace LiveSPICE {

class Semaphore;
// Signal the semaphore. Doesn't block, safe to call from the audio thread.
void signalSemaphore (Semaphore& semaphore);

class RunAhead
{
public:
	// Process(in, out, n) processes n samples (n <= MaxBlock) on the worker thread. BeforeProcess is called on the
	// worker thread before each call to Process (to apply parameter changes).
	using ProcessFn = std::function<void (const double* in, double* out, int n)>;
	using BeforeFn = std::function<void ()>;

	RunAhead (int latency, int maxBlock, double sampleRate, ProcessFn process, BeforeFn before);
	~RunAhead ();

	int latency () const { return latency_; }

	// Called by the host's audio thread: push n input samples, and get the output delayed by the latency. Never
	// blocks. If the worker hasn't produced the output in time (it fell behind by more than the latency), the
	// missing samples are silent.
	template <typename T>
	void process (const T* in, T* out, int n);

	// Number of output samples that weren't ready in time (since the start).
	uint64_t underruns () const { return underruns_.load (std::memory_order_relaxed); }

private:
	void run ();

	const int latency_;
	const int maxBlock_;
	const double sampleRate_;
	ProcessFn process_;
	BeforeFn before_;

	// Ring buffers, indexed by absolute sample index modulo capacity (a power of 2).
	uint64_t mask_;
	std::vector<double> input_;
	std::vector<double> output_;
	// Number of input samples written by the audio thread.
	std::atomic<uint64_t> written_ {0};
	// Number of output samples produced by the worker.
	std::atomic<uint64_t> produced_ {0};
	std::atomic<uint64_t> underruns_ {0};

	std::unique_ptr<Semaphore> wake_;
	std::atomic<bool> stop_ {false};
	std::thread worker_;
};

template <typename T>
void RunAhead::process (const T* in, T* out, int n)
{
	uint64_t w = written_.load (std::memory_order_relaxed);
	for (int i = 0; i < n; ++i)
		input_[(w + i) & mask_] = in ? static_cast<double> (in[i]) : 0.0;
	written_.store (w + n, std::memory_order_release);
	signalSemaphore (*wake_);

	// Output sample i of this block is the output for input sample w + i - latency.
	uint64_t produced = produced_.load (std::memory_order_acquire);
	uint64_t missing = 0;
	for (int i = 0; i < n; ++i)
	{
		int64_t j = static_cast<int64_t> (w + i) - latency_;
		if (j < 0)
			out[i] = 0;
		else if (static_cast<uint64_t> (j) < produced)
			out[i] = static_cast<T> (output_[j & mask_]);
		else
		{
			out[i] = 0;
			++missing;
		}
	}
	if (missing)
		underruns_.fetch_add (missing, std::memory_order_relaxed);
}

} // namespace LiveSPICE
