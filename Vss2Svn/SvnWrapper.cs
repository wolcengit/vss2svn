using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Hpdi.Vss2Svn
{
    class SvnWrapper
    {
        private const string TrunkDirectory = "trunk";
        private const string TagsDirectory = "tags";
        private const string VssLabelDirectory = "vsslabels";

        private readonly string workingCopyPath;
        private readonly string trunkPath;
        private readonly string labelPath;
        private readonly string tagPath;
        private readonly Logger logger;
        private readonly Stopwatch stopwatch = new Stopwatch();
        private string svnExecutable = "svn.exe";
        private string svnInitialArguments = null;
        private bool shellQuoting = false;
        private Encoding commitEncoding = Encoding.UTF8;
        private readonly bool useSvnStandardDirStructure;

        public TimeSpan ElapsedTime
        {
            get { return stopwatch.Elapsed; }
        }

        public string SvnExecutable
        {
            get { return svnExecutable; }
            set { svnExecutable = value; }
        }

        public string SvnInitialArguments
        {
            get { return svnInitialArguments; }
            set { svnInitialArguments = value; }
        }

        public bool ShellQuoting
        {
            get { return shellQuoting; }
            set { shellQuoting = value; }
        }

        public Encoding CommitEncoding
        {
            get { return commitEncoding; }
            set { commitEncoding = value; }
        }

        public bool UseSvnStandardDirStructure
        {
            get { return useSvnStandardDirStructure; }
        }

        public SvnWrapper(string workingCopyPath, bool useSvnStandardDirStructure, Logger logger, IWin32Window parentWindow)
        {
            this.workingCopyPath = workingCopyPath;
            this.trunkPath = Path.Combine(workingCopyPath, TrunkDirectory);
            this.tagPath = Path.Combine(workingCopyPath, TagsDirectory);
            this.labelPath = Path.Combine(workingCopyPath, VssLabelDirectory);
            this.useSvnStandardDirStructure = useSvnStandardDirStructure;
            this.logger = logger;
            _ = parentWindow;
        }

        public bool FindExecutable()
        {
            if (!FindSvnExecutable(out svnExecutable, out svnInitialArguments))
            {
                return false;
            }
            shellQuoting = svnInitialArguments != null;
            return true;
        }

        public void Init()
        {
        }

        public void SetConfig(string name, string value)
        {
        }

        public bool Add(string path)
        {
            var startInfo = GetStartInfo("add --force --depth infinity -- " + Quote(path, shellQuoting));
            return ExecuteUnless(startInfo, "did not match any files");
        }

        public bool Add(IEnumerable<string> paths)
        {
            if (CollectionUtil.IsEmpty(paths))
            {
                return false;
            }
            return paths
                .Select(Add)
                .Aggregate(true, (state, val) => state & val);
        }

        public bool AddAll()
        {
            var startInfo = GetStartInfo("status --depth infinity -- " + Quote(workingCopyPath, shellQuoting));
            string stdout, stderr;
            if (Execute(startInfo, out stdout, out stderr) != 0)
            {
                return false;
            }

            var overallStatus = true;
            foreach (var line in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length < 8)
                {
                    continue;
                }

                var status = line[0];
                var path = line.Substring(7).Trim();
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }

                if (status == '!')
                {
                    logger.WriteLine("Commit: Deleting file {0} due to status = missing", path);
                    overallStatus &= ExecuteUnless(
                        GetStartInfo("delete --force -- " + Quote(path, shellQuoting)), null);
                }
                else if (status == '?')
                {
                    logger.WriteLine("Commit: Adding file {0} due to status = unversioned", path);
                    overallStatus &= ExecuteUnless(
                        GetStartInfo("add --force --depth infinity -- " + Quote(path, shellQuoting)), null);
                }
            }
            return overallStatus;
        }

        public void Remove(string path, bool recursive)
        {
            var args = "delete --force" + (recursive ? " --depth infinity" : "") +
                " -- " + Quote(path, shellQuoting);
            ExecuteUnless(GetStartInfo(args), null);
        }

        public void Move(string sourcePath, string destPath)
        {
            var args = "move --force --parents -- " +
                Quote(sourcePath, shellQuoting) + " " + Quote(destPath, shellQuoting);
            ExecuteUnless(GetStartInfo(args), null);
        }

        public bool Commit(string authorName, string authorEmail, string comment, DateTime localTime)
        {
            if (string.IsNullOrEmpty(authorName))
            {
                return false;
            }

            TempFile commentFile;
            var args = "commit";
            AddComment(comment, ref args, out commentFile);
            args += RevisionProperties(authorName, localTime);
            args += " -- " + Quote(CommitTarget, shellQuoting);

            using (commentFile)
            {
                string stdout, stderr;
                var startInfo = GetStartInfo(args);
                var exitCode = Execute(startInfo, out stdout, out stderr);
                if (exitCode != 0)
                {
                    FailExitCode(startInfo.FileName, startInfo.Arguments, stdout, stderr, exitCode);
                }

                if (!Regex.IsMatch(stdout, @"Committed revision\s+\d+\.", RegexOptions.IgnoreCase))
                {
                    logger.WriteLine("SVN commit produced no revision; nothing was committed");
                    return false;
                }
            }

            return Update(workingCopyPath);
        }

        public bool Update(string path)
        {
            var startInfo = GetStartInfo("update -- " + Quote(path, shellQuoting));
            return ExecuteUnless(startInfo, null);
        }

        public void VssLabel(string name, string taggerName, string taggerEmail, string comment, DateTime localTime, string taggedPath)
        {
            var codeBasePath = useSvnStandardDirStructure ? trunkPath : workingCopyPath;
            var relativePath = taggedPath.StartsWith(codeBasePath, StringComparison.OrdinalIgnoreCase)
                ? taggedPath.Substring(codeBasePath.Length)
                : null;

            string sourceUrl;
            string codeBaseUrl;
            string labelBaseUrl;
            try
            {
                sourceUrl = GetInfo(taggedPath, "url");
                codeBaseUrl = GetInfo(codeBasePath, "url");
                labelBaseUrl = GetInfo(labelPath, "url");
            }
            catch (Exception)
            {
                throw new ArgumentException(string.Format("invalid path {0}", taggedPath));
            }

            if (relativePath == null)
            {
                throw new ArgumentException(string.Format("invalid path {0}", taggedPath));
            }

            var suffixFromUrl = sourceUrl.StartsWith(codeBaseUrl, StringComparison.OrdinalIgnoreCase);
            var sourceSuffix = suffixFromUrl ? sourceUrl.Substring(codeBaseUrl.Length) : relativePath;
            var escapedSuffix = suffixFromUrl ? sourceSuffix.Trim('/') : EscapeUrlPath(sourceSuffix);
            var targetUrl = labelBaseUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(name) +
                (escapedSuffix.Length > 0 ? "/" + escapedSuffix : "");

            string existingUrl;
            if (TryGetInfo(targetUrl, "url", out existingUrl))
            {
                TempFile deleteCommentFile;
                var deleteArgs = "delete";
                AddComment(comment, ref deleteArgs, out deleteCommentFile);
                deleteArgs += RevisionProperties(taggerName, localTime);
                deleteArgs += " -- " + Quote(targetUrl, shellQuoting);
                using (deleteCommentFile)
                {
                    ExecuteUnless(GetStartInfo(deleteArgs), null);
                }
            }

            TempFile copyCommentFile;
            var copyArgs = "copy --parents";
            AddComment(comment, ref copyArgs, out copyCommentFile);
            copyArgs += RevisionProperties(taggerName, localTime);
            copyArgs += " " + Quote(sourceUrl, shellQuoting) + " " + Quote(targetUrl, shellQuoting);
            using (copyCommentFile)
            {
                ExecuteUnless(GetStartInfo(copyArgs), null);
            }

            Update(workingCopyPath);
        }

        public void Tag(string name, string taggerName, string taggerEmail, string comment, DateTime localTime, string taggedPath)
        {
            var workingCopyUrl = GetInfo(workingCopyPath, "url");
            var sourceUrl = useSvnStandardDirStructure ? GetInfo(trunkPath, "url") : workingCopyUrl;
            var tagsUrl = useSvnStandardDirStructure ? GetInfo(tagPath, "url") : workingCopyUrl;
            var tagUrl = tagsUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(name);

            TempFile commentFile;
            var args = "copy --parents";
            AddComment(comment, ref args, out commentFile);
            args += RevisionProperties(taggerName, localTime);
            args += " " + Quote(sourceUrl, shellQuoting) + " " + Quote(tagUrl, shellQuoting);
            using (commentFile)
            {
                ExecuteUnless(GetStartInfo(args), null);
            }

            Update(workingCopyPath);
        }

        public static bool ValidateWorkingCopy(string repositoryPath)
        {
            try
            {
                string executable, initialArguments;
                if (!FindSvnExecutable(out executable, out initialArguments))
                {
                    return false;
                }

                var startInfo = CreateStartInfo(executable, initialArguments, repositoryPath,
                    "info --show-item url -- " + Quote(repositoryPath, false));
                string stdout, stderr;
                return RunProcess(startInfo, out stdout, out stderr) == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private string CommitTarget
        {
            get { return useSvnStandardDirStructure ? trunkPath : workingCopyPath; }
        }

        private string GetInfo(string target, string item)
        {
            string value;
            if (!TryGetInfo(target, item, out value))
            {
                var args = "info --show-item " + item + " -- " + Quote(target, shellQuoting);
                var startInfo = GetStartInfo(args);
                string stdout, stderr;
                var exitCode = Execute(startInfo, out stdout, out stderr);
                FailExitCode(startInfo.FileName, startInfo.Arguments, stdout, stderr, exitCode);
            }
            return value;
        }

        private bool TryGetInfo(string target, string item, out string value)
        {
            value = null;
            var args = "info --show-item " + item + " -- " + Quote(target, shellQuoting);
            var startInfo = GetStartInfo(args);
            string stdout, stderr;
            try
            {
                if (Execute(startInfo, out stdout, out stderr) != 0)
                {
                    return false;
                }
            }
            catch (Exception)
            {
                return false;
            }
            value = stdout.Trim();
            return value.Length > 0;
        }

        private static string EscapeUrlPath(string path)
        {
            return string.Join("/", path.Replace('\\', '/')
                .Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
        }

        private string RevisionProperties(string authorName, DateTime localTime)
        {
            return " --with-revprop " + Quote("svn:author=" + authorName, shellQuoting) +
                " --with-revprop " + Quote("svn:date=" + FormatSvnDate(localTime), shellQuoting);
        }

        private static string FormatSvnDate(DateTime localTime)
        {
            return TimeZoneInfo.ConvertTimeToUtc(localTime)
                .ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
        }

        private void AddComment(string comment, ref string args, out TempFile tempFile)
        {
            tempFile = null;
            if (string.IsNullOrEmpty(comment))
            {
                args += " -m \"\"";
            }
            else
            {
                tempFile = new TempFile();
                tempFile.Write(comment, new UTF8Encoding(false));
                args += " -F " + Quote(tempFile.Name, shellQuoting);
            }
        }

        private sealed class TempFile : IDisposable
        {
            private readonly string name;
            private readonly FileStream fileStream;

            public string Name
            {
                get { return name; }
            }

            public TempFile()
            {
                name = Path.GetTempFileName();
                fileStream = new FileStream(name, FileMode.Truncate, FileAccess.Write, FileShare.Read);
            }

            public void Write(string text, Encoding encoding)
            {
                var bytes = encoding.GetBytes(text);
                fileStream.Write(bytes, 0, bytes.Length);
                fileStream.Flush();
            }

            public void Dispose()
            {
                if (fileStream != null)
                {
                    fileStream.Dispose();
                }
                if (name != null)
                {
                    File.Delete(name);
                }
            }
        }

        private ProcessStartInfo GetStartInfo(string args)
        {
            return CreateStartInfo(svnExecutable, svnInitialArguments, workingCopyPath, args);
        }

        private static ProcessStartInfo CreateStartInfo(string executable, string initialArguments, string workingDirectory, string args)
        {
            if (!string.IsNullOrEmpty(initialArguments))
            {
                args = initialArguments + " " + args;
            }

            var startInfo = new ProcessStartInfo(executable, args);
            startInfo.UseShellExecute = false;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.WorkingDirectory = workingDirectory;
            startInfo.CreateNoWindow = true;
            return startInfo;
        }

        private bool ExecuteUnless(ProcessStartInfo startInfo, string unless)
        {
            string stdout, stderr;
            int exitCode = Execute(startInfo, out stdout, out stderr);
            if (exitCode != 0)
            {
                if (string.IsNullOrEmpty(unless) ||
                    ((string.IsNullOrEmpty(stdout) || !stdout.Contains(unless)) &&
                     (string.IsNullOrEmpty(stderr) || !stderr.Contains(unless))))
                {
                    FailExitCode(startInfo.FileName, startInfo.Arguments, stdout, stderr, exitCode);
                }
            }
            return exitCode == 0;
        }

        private static void FailExitCode(string exec, string args, string stdout, string stderr, int exitCode)
        {
            throw new ProcessExitException(
                string.Format("svn returned exit code {0}", exitCode),
                exec, args, stdout, stderr);
        }

        private int Execute(ProcessStartInfo startInfo, out string stdout, out string stderr)
        {
            logger.WriteLine("Executing: {0} {1}", startInfo.FileName, startInfo.Arguments);
            stopwatch.Start();
            try
            {
                var exitCode = RunProcess(startInfo, out stdout, out stderr);
                foreach (var line in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    logger.WriteLine("> {0}", line);
                }
                foreach (var line in stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    logger.WriteLine("! {0}", line);
                }
                return exitCode;
            }
            catch (FileNotFoundException e)
            {
                throw new ProcessException("Executable not found.",
                    e, startInfo.FileName, startInfo.Arguments);
            }
            catch (Win32Exception e)
            {
                throw new ProcessException("Error executing external process.",
                    e, startInfo.FileName, startInfo.Arguments);
            }
            finally
            {
                stopwatch.Stop();
            }
        }

        private static int RunProcess(ProcessStartInfo startInfo, out string stdout, out string stderr)
        {
            using (var process = Process.Start(startInfo))
            {
                if (process == null)
                {
                    throw new ProcessException("Unable to start process.",
                        null, startInfo.FileName, startInfo.Arguments);
                }

                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                stdout = stdoutTask.GetAwaiter().GetResult();
                stderr = stderrTask.GetAwaiter().GetResult();
                return process.ExitCode;
            }
        }

        private static bool FindSvnExecutable(out string executable, out string initialArguments)
        {
            string foundPath;
            if (FindInPathVar("svn.exe", out foundPath) || FindInPathVar("svn", out foundPath))
            {
                executable = foundPath;
                initialArguments = null;
                return true;
            }
            if (FindInPathVar("svn.cmd", out foundPath))
            {
                executable = "cmd.exe";
                initialArguments = "/c svn";
                return true;
            }
            executable = null;
            initialArguments = null;
            return false;
        }

        private static bool FindInPathVar(string filename, out string foundPath)
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(path))
            {
                return FindInPaths(filename, path.Split(Path.PathSeparator), out foundPath);
            }
            foundPath = null;
            return false;
        }

        private static bool FindInPaths(string filename, IEnumerable<string> searchPaths, out string foundPath)
        {
            foreach (var searchPath in searchPaths)
            {
                var path = Path.Combine(searchPath, filename);
                if (File.Exists(path))
                {
                    foundPath = path;
                    return true;
                }
            }
            foundPath = null;
            return false;
        }

        private static string Quote(string arg, bool shellQuoting)
        {
            if (string.IsNullOrEmpty(arg))
            {
                return "\"\"";
            }

            StringBuilder buf = null;
            for (var i = 0; i < arg.Length; ++i)
            {
                var c = arg[i];
                if (buf == null && NeedsQuoting(c, shellQuoting))
                {
                    buf = new StringBuilder(arg.Length + 2);
                    buf.Append('"');
                    buf.Append(arg, 0, i);
                }
                if (buf != null)
                {
                    if (c == '"')
                    {
                        buf.Append('\\');
                    }
                    buf.Append(c);
                }
            }
            if (buf != null)
            {
                buf.Append('"');
                return buf.ToString();
            }
            return arg;
        }

        private static bool NeedsQuoting(char c, bool shellQuoting)
        {
            return char.IsWhiteSpace(c) || c == '"' ||
                (shellQuoting && (c == '&' || c == '|' || c == '<' || c == '>' || c == '^' || c == '%'));
        }
    }
}
