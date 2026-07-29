using System.Reflection;
using System.Runtime.InteropServices;

// AssemblyTitle becomes the Win32 FileDescription, which is the program name Windows
// shows in the UAC consent dialog — this exe elevates for --install/--uninstall (SCM
// registration needs admin), so keep it Hebrew or the prompt reads as an unrecognised
// English internal name. Same reason Company is set: it fills the publisher line for an
// unsigned exe. The technical description moves to AssemblyDescription's own line below.
[assembly: AssemblyTitle("כלי קודש")]
[assembly: AssemblyDescription("שירות אינדוקס קבצים — כלי קודש")]
[assembly: AssemblyCompany("כלי קודש")]
[assembly: AssemblyProduct("כלי קודש")]
[assembly: AssemblyCopyright("")]
[assembly: ComVisible(false)]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
