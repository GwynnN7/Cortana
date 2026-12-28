namespace CortanaLib.Contracts;

/// Live snapshot of one running process (used by the kiosk process tracker modal and AI inspection tool).
public sealed record ProcessDetails(
	int Pid,
	string Name,
	string RawName,
	string State,
	string User,
	string ParentName,
	int ParentPid,
	long UptimeSeconds,
	int Threads,
	int Nice,
	int OpenFds,
	string Executable,
	string WorkingDir,
	string Command,
	double CpuPercent,
	double GpuPercent,
	int RamMb,
	int VramMb,
	int GroupCount,
	bool Alive = true);
