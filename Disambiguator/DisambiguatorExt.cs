using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using System.Text;
using System.Runtime.ConstrainedExecution;
using System.Security;
using System.Windows.Automation;

using KeePass;
using KeePass.Plugins;
using KeePass.Forms;
using KeePass.UI;
using KeePass.Util;
using KeePass.Util.Spr;
using KeePassLib.Collections;
using KeePassLib.Utility;
using KeePassLib;
using KeePassLib.Security;
using KeePassLib.Cryptography.PasswordGenerator;


namespace Disambiguator
{
    /// <summary>
    /// Main Disambiguator plugin
    /// 
    /// NOTE: do NOT use string interpolation anywhere, use string.Format()
    /// PLGX format won't work with string interpolation
    /// 
    /// </summary>
    public sealed class DisambiguatorExt : Plugin
    {
        private IPluginHost _keePassHost;

        /// <summary>
        /// has reports been turned on in UI
        /// </summary>
        private bool _reportOn = false;

        /// <summary>
        /// is reporting on for this invocation
        /// In other words, reporting MIGHT have been turned on by the {REPORT} tag
        /// </summary>
        private bool _report = false;

        /// <summary>
        /// used to turn logging on or off dynamically
        /// </summary>
        private static bool _loggingOn = false;

        /// <summary>
        /// used to control the depth of control tree traversal.
        /// Anything more than 2 or 3 is not recommended.
        /// </summary>
        private static int _depth = 3;

        /// <summary>
        /// false (default): title AND (any {exe:} OR any {ctl:}) must match
        /// true: title AND every {exe:} AND every {ctl:} must match
        /// Stored in the KeePass configuration file.
        /// </summary>
        private const string CONFIG_MATCH_ALL_TAGS = "Disambiguator.MatchAllTags";
        private bool _matchAllTags = false;

        private string _exePath = null;
        private string _exeFile = null;
        private int _matchCount = 0;
        private List<UIElement> _currentUIElements = null;

        /// <summary>
        /// target window of the current invocation. The control tree is only
        /// traversed on demand (when a {ctl:} tag actually has to be checked).
        /// </summary>
        private IntPtr _targetWindowHandle = IntPtr.Zero;
        private bool _controlTreeResolved = false;

        /// <summary>
        /// max. time (ms) UI Automation may take per AutoType invocation.
        /// UI Automation runs on a background thread, KeePass waits at most this long.
        /// </summary>
        private const int UIA_TIME_BUDGET_MS = 3000;
        private readonly System.Diagnostics.Stopwatch _uiaBudget = new System.Diagnostics.Stopwatch();

        /// <summary>
        /// cache for compiled match patterns (null = pattern is not a valid regex)
        /// </summary>
        private static Dictionary<string, Regex> _patternRegexes = new Dictionary<string, Regex>();

        private static readonly object _logLock = new object();


        public override string UpdateUrl
        {
            get { return "https://raw.githubusercontent.com/drventure/Disambiguator/master/VERSION"; }
        }


        public override bool Initialize(IPluginHost host)
        {
            Debug("Starting...");

            if (host == null) return false;

            _keePassHost = host;
            _matchAllTags = host.CustomConfig.GetBool(CONFIG_MATCH_ALL_TAGS, false);

            AutoType.SequenceQuery += AutoType_SequenceQuery;
            AutoType.SequenceQueriesBegin += AutoType_SequenceQueriesBegin;
            AutoType.SequenceQueriesEnd += AutoType_SequenceQueriesEnd;

            Debug("Initialization done");
            return true; // Initialization successful
        }


        /// <summary>
        /// Provide our menu item to KeePass
        /// </summary>
        /// <param name="t"></param>
        /// <returns></returns>
        public override ToolStripMenuItem GetMenuItem(PluginMenuType t)
        {
            // Provide a menu item for the main location(s)
            ToolStripMenuItem menuItem = new ToolStripMenuItem();
            switch (t)
            {
                case PluginMenuType.Main:
                    menuItem.Text = "The Disambiguator Options";
                    menuItem.Click += this.OnMainOptionsClicked;
                    var subMenu = new ToolStripMenuItem()
                    {
                        Text = "Report",
                        CheckOnClick = true,
                        Checked = false,
                    };
                    subMenu.Click += this.OnSetReportClicked;
                    menuItem.DropDownItems.Add(subMenu);

                    subMenu = new ToolStripMenuItem()
                    {
                        Text = "Logging",
                        CheckOnClick = true,
                        Checked = false,
                    };
                    subMenu.Click += this.OnSetLoggingClicked;
                    menuItem.DropDownItems.Add(subMenu);

                    subMenu = new ToolStripMenuItem()
                    {
                        Text = "Require All Tags To Match (AND)",
                        CheckOnClick = true,
                        Checked = _matchAllTags,
                    };
                    subMenu.Click += this.OnSetMatchAllTagsClicked;
                    menuItem.DropDownItems.Add(subMenu);

                    subMenu = new ToolStripMenuItem()
                    {
                        Text = "Help",
                    };
                    subMenu.Click += this.OnHelpClicked;
                    menuItem.DropDownItems.Add(subMenu);
                    break;

                //case PluginMenuType.Group:
                //    menuItem.Text = "The Disambiguator Options";
                //    menuItem.Click += this.OnGroupOptionsClicked;
                //    break;

                //case PluginMenuType.Tray:
                //    menuItem.Text = "The Disambiguator Options";
                //    menuItem.Click += this.OnTrayOptionsClicked;
                //    break;

                //case PluginMenuType.Entry:
                //    menuItem.Text = "The Disambiguator Options";
                //    menuItem.Click += this.OnEntryOptionsClicked;
                //    break;

                default:
                    //no menus anywhere else
                    menuItem = null;
                    break;
            }

            return menuItem;
        }

        private void OnSetLoggingClicked(object sender, EventArgs e)
        {
            var menuItem = sender as ToolStripMenuItem;
            _loggingOn = menuItem.Checked;

            if (_loggingOn)
            {
                MessageBox.Show("Disambiguator Logging is now enabled\r\n\r\n" +
                    "With logging on, a Disambiguator.log file will be written to\r\n" +
                    "the current user's Desktop.\r\n\r\n" +
                    "It is recommended to only turn on logging when asked to by\r\n" +
                    "The Disambiguator development team."
                    , "The Disambiguator", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void OnSetMatchAllTagsClicked(object sender, EventArgs e)
        {
            var menuItem = sender as ToolStripMenuItem;
            _matchAllTags = menuItem.Checked;
            if (_keePassHost != null) _keePassHost.CustomConfig.SetBool(CONFIG_MATCH_ALL_TAGS, _matchAllTags);
            Debug("Require all tags to match: {0}", _matchAllTags);
        }

        private void OnHelpClicked(object sender, EventArgs e)
        {
            new DisambiguatorHelp().ShowDialog();
        }


        private void OnSetReportClicked(object sender, EventArgs e)
        {
            var menuItem = sender as ToolStripMenuItem;

            _reportOn = menuItem.Checked;
            if (_reportOn)
            {
                MessageBox.Show("Disambiguator Reporting is now enabled\r\n\r\n" +
                    "With reporting on, pressing the AutoType hotkey will instead\r\n" +
                    "evaluate the target application and display a report of the\r\n" +
                    "executable name and various control details you can use\r\n" +
                    "to pinpoint the specific autotype sequence to use."
                    , "The Disambiguator", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
            }
            else
            {
                MessageBox.Show("Disambiguator Reporting is now disabled\r\n\r\n" +
                    "Standard autotype functionality will now resume."
                    , "The Disambiguator", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }


        private void OnEntryOptionsClicked(object sender, EventArgs e)
        {
            //MessageBox.Show("Only for test right now");
        }


        private void OnTrayOptionsClicked(object sender, EventArgs e)
        {
            //MessageBox.Show("Only for test right now");
        }


        private void OnGroupOptionsClicked(object sender, EventArgs e)
        {
            //MessageBox.Show("Only for test right now");
        }


        private void OnMainOptionsClicked(object sender, EventArgs e)
        {
            //MessageBox.Show("Only for test right now");
        }


        /// <summary>
        /// Event fired once when AutoType is invoked for a target window
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void AutoType_SequenceQueriesBegin(object sender, SequenceQueriesEventArgs e)
        {
            try
            {
                Debug("Sequence Queries Begin");

                _exePath = getExecutableFromHwnd(e.TargetWindowHandle).ToLower();
                _exeFile = Path.GetFileName(_exePath);
                _report = _reportOn;
                _matchCount = 0;

                //the control tree is not traversed for every AutoType
                //invocation, but only on demand (see EnsureControlTree)
                _targetWindowHandle = e.TargetWindowHandle;
                _currentUIElements = null;
                _controlTreeResolved = false;
                _uiaBudget.Reset();

                if (_report)
                {
                    //report mode: analyze the complete target window (incl. text)
                    //synchronously and show the report window
                    _currentUIElements = TraverseControlTree(_targetWindowHandle, _depth, true);
                    _controlTreeResolved = true;
                    TestOutput.ShowOnTop();
                }
            }
            catch (Exception ex)
            {
                Debug("Error In AutoType_SequenceQueriesBegin: " + ex.ToString());
            }
        }


        /// <summary>
        /// Traverse the control tree from the parent element and build of a list of control elements to be tested
        /// Do this only once per invocation because it could be expensive
        /// This version traverses the ENTIRE control tree from the given window on down.
        /// Depending on depth, this could take significant time
        /// </summary>
        /// <param name="parent"></param>
        /// <param name="ctlParam"></param>
        /// <returns></returns>
        /// <summary>
        /// resolve the control tree once per invocation, on a background thread
        /// with a time budget, so an expensive or unresponsive target can't freeze KeePass.
        /// Control text is NOT extracted here (see EnsureText).
        /// </summary>
        private List<UIElement> EnsureControlTree()
        {
            if (_controlTreeResolved) return _currentUIElements;
            _controlTreeResolved = true;

            var hWnd = _targetWindowHandle;
            var depth = _depth;
            _uiaBudget.Restart();
            _currentUIElements = RunWithinBudget(() => TraverseControlTree(hWnd, depth, false), "control tree traversal")
                ?? new List<UIElement>();
            return _currentUIElements;
        }


        /// <summary>
        /// extract the text of a control on demand (expensive), within the time budget
        /// </summary>
        private string EnsureText(UIElement uiElement)
        {
            if (uiElement.TextResolved) return uiElement.Text;
            uiElement.TextResolved = true;
            uiElement.Text = RunWithinBudget(() => TextExtractor.ExtractText(uiElement), "text extraction")
                ?? string.Empty;
            return uiElement.Text;
        }


        /// <summary>
        /// run UI Automation work on a background thread and wait at most for the
        /// remaining time budget of this invocation. Returns null on timeout or error.
        /// </summary>
        private T RunWithinBudget<T>(Func<T> work, string what) where T : class
        {
            var remaining = UIA_TIME_BUDGET_MS - (int)_uiaBudget.ElapsedMilliseconds;
            if (remaining <= 0)
            {
                Debug("   Time budget exhausted, skipping {0}", what);
                return null;
            }

            try
            {
                var task = System.Threading.Tasks.Task.Run(work);
                if (task.Wait(remaining)) return task.Result;
                Debug("   {0} did not finish within {1} ms, giving up", what, UIA_TIME_BUDGET_MS);
            }
            catch (Exception ex)
            {
                Debug("   Error during {0}: {1}", what, ex.ToString());
            }
            return null;
        }


        private List<UIElement> TraverseControlTree(IntPtr targetWindowHandle, int depth, bool withText)
        {
            Debug("Traversing Control Tree...");
            var uiElements = new List<UIElement>();

            //guard condition, not target handle means nothing we can do
            //so just return an empty element list
            if (targetWindowHandle.Equals(IntPtr.Zero)) return uiElements;

            try
            {
                ReportWrite("   Application of current target window: \"{0}\"", _exePath);

                var uiElement = UIElementFromWindowHandle(targetWindowHandle, withText);
                if (uiElement != null)
                {
                    uiElements.Add(uiElement);
                    var indent = "   ";
                    ReportWrite(indent, uiElement);

                    //Doesn't appear to be of much value
                    //var parentID = uiaObject.GetCurrentPropertyValue(AutomationElement.AutomationIdProperty);
                    //ReportWrite("{0}ParentID: {0}", parentID);

                    //add children down to requested depth
                    uiElements.AddRange(TraverseControlChildren(uiElement.uiaObject, depth, indent, withText));
                }
            }
            catch (Exception ex)
            {
                //only log, no MessageBox in the middle of an AutoType
                Debug("Error while traversing Target App: " + ex.ToString());
            }
            return uiElements;
        }


        /// <summary>
        /// Traverse the given controls  children, recursively down to the given depth
        /// NOTE: depth of -1 means traverse the entire tree. Not recommended.
        /// </summary>
        /// <param name="parent"></param>
        /// <param name="ctlParam"></param>
        /// <returns></returns>
        private List<UIElement> TraverseControlChildren(AutomationElement uiaObject, int depth, string indent, bool withText)
        {
            var uiElements = new List<UIElement>();

            //once we've drilled down to the required depth, don't go any further
            depth--;
            if (depth == 0) return uiElements;
            indent = indent + "   ";

            try
            {
                // Find all children of this element
                AutomationElementCollection elementCollection = uiaObject.FindAll(TreeScope.Children, Condition.TrueCondition);
                foreach (AutomationElement child in elementCollection)
                {
                    var uiElement = UIElementFromAutomationElement(child, withText);
                    if (uiElement != null)
                    {
                        uiElements.Add(uiElement);
                        ReportWrite(indent, uiElement);

                        uiElements.AddRange(TraverseControlChildren(child, depth, indent, withText));
                    }
                }
            }
            catch (Exception ex)
            {
                //only log, no MessageBox in the middle of an AutoType
                Debug("Error while traversing Target App: " + ex.ToString());
            }
            return uiElements;
        }


        private UIElement UIElementFromWindowHandle(IntPtr hWnd, bool withText)
        {
            UIElement uiElement = null;
            var uiaObject = AutomationElement.FromHandle(hWnd);
            if (uiaObject == null) return uiElement;

            uiElement = new UIElement()
            {
                hWnd = hWnd,
                uiaObject = uiaObject,
            };

            return ResolveUIElement(uiElement, withText);
        }


        private UIElement UIElementFromAutomationElement(AutomationElement uiaObject, bool withText)
        {
            UIElement uiElement = null;
            if (uiaObject == null) return uiElement;

            var hWnd = new IntPtr((int)uiaObject.GetCurrentPropertyValue(AutomationElement.NativeWindowHandleProperty));
            uiElement = new UIElement()
            {
                hWnd = hWnd,
                uiaObject = uiaObject,
            };

            return ResolveUIElement(uiElement, withText);
        }


        private UIElement ResolveUIElement(UIElement uiElement, bool withText)
        {
            //attempt each of these resolutions, but if they fail, just ignore
            const string FAILED = "!Failed to resolve!";
            var msg = FAILED;
            try
            {
                uiElement.ID = uiElement.uiaObject.GetCurrentPropertyValue(AutomationElement.AutomationIdProperty) as string;
                Debug("   Resolved ID: " + uiElement.ID);
            }
            catch (Exception ex)
            {
                Debug("   Unable to resolve AutomationID: " + ex.ToString());
                uiElement.ID = msg;
            };
            try
            {
                uiElement.Name = uiElement.uiaObject.GetCurrentPropertyValue(AutomationElement.NameProperty) as string;
                Debug("   Resolved Name: " + uiElement.Name);
            }
            catch (Exception ex)
            {
                Debug("   Unable to resolve Name: " + ex.ToString());
                uiElement.Name = msg;
            };
            try
            {
                uiElement.Class = uiElement.uiaObject.GetCurrentPropertyValue(AutomationElement.ClassNameProperty) as string;
                Debug("   Resolved Class: " + uiElement.Class);
            }
            catch (Exception ex)
            {
                Debug("   Unable to resolve Class: " + ex.ToString());
                uiElement.Class = msg;
            };
            try
            {
                uiElement.Type = uiElement.uiaObject.GetCurrentPropertyValue(AutomationElement.ControlTypeProperty) as string;
                Debug("   Resolved ControlType: " + uiElement.Type);
            }
            catch (Exception ex)
            {
                Debug("   Unable to resolve ControlType: " + ex.ToString());
                uiElement.Type = msg;
            };
            try
            {
                uiElement.Bounds = uiElement.uiaObject.GetBounds();
                Debug("   Resolved BoundingRectangle: " + uiElement.Bounds.ToString());   
            }
            catch (Exception ex)
            {
                Debug("   Unable to resolve BoundingRectangle: " + ex.ToString());
            };

            //if we've got bounds, try several approaches to get the control text
            //only when requested (report mode), otherwise on demand via EnsureText
            if (!withText) return uiElement;
            uiElement.TextResolved = true;
            try
            {
                uiElement.Text = TextExtractor.ExtractText(uiElement);
            }
            catch (Exception ex)
            {
                Debug("   Unable to extract raw control text: " + ex.ToString());
            }

            return uiElement;
        }


        /// <summary>
        /// Event fired once when Autotype sequence processes is complete
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void AutoType_SequenceQueriesEnd(object sender, SequenceQueriesEventArgs e)
        {
            var msg = string.Format("Sequence Queries Ended with {0} Matched Sequence{1}. ", _matchCount, _matchCount > 1 ? "s" : "");
            if (_report)
            {
                msg = msg + "Reporting has been turned on, so actual matching is disabled. ";
            }
            Debug(msg);

            //free the memory
            _currentUIElements = null;
        }


        /// <summary>
        /// Event fired for each possible sequence to allow us to determine
        /// whether the target window matches the provided sequence
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void AutoType_SequenceQuery(object sender, SequenceQueryEventArgs e)
        {
            try
            {
                //if reporting is on, we don't actually try to match anything
                if (_report) return;

                //main win title and AutoType sequence for this entry
                //we have to check this separately from the custom associations
                var autoTypeSequenceTitle = e.Entry.Strings.ReadSafe("Title");
                string entryAutoTypeSequence = e.Entry.GetAutoTypeSequence();

                try
                {
                    MatchSequence(autoTypeSequenceTitle, entryAutoTypeSequence, e);
                }
                catch (Exception ex)
                {
                    Debug("Error In AutoType_SequenceQuery matching title. Error: {0}", ex);
                }

                //run through the target window associations looking for match elements
                foreach (AutoTypeAssociation association in e.Entry.AutoType.Associations)
                {
                    //get the window name (this would usually contain the TITLE of the window
                    //that would match
                    try
                    {
                        var winName = association.WindowName;
                        MatchSequence(winName, association.Sequence, e);
                    }
                    catch (Exception ex)
                    {
                        Debug("Error In AutoType_SequenceQuery matching AutoType Association, Error: {0}", ex);
                    }
                }

                Debug("Finished AutoType_SequenceQuery");
            }
            catch (Exception ex)
            {
                Debug("Error In AutoType_SequenceQuery: {0}", ex);
            }
        }


        /// <summary>
        /// Given a windowName and a sequence, determine whether there's match and if so
        /// add it to the list of matches
        /// </summary>
        /// <param name="winName"></param>
        /// <param name="sequence"></param>
        /// <param name="e"></param>
        public void MatchSequence(string winName, string sequence, SequenceQueryEventArgs e)
        {
            //clear all parameters and flags
            var match = false;

            Debug("MatchSequence winName='{0}'  sequence='{1}'  eventId='{2}'  TargetTitle='{3}'  TargetHandle='{4}'", winName, sequence, e.EventID, e.TargetWindowTitle, e.TargetWindowHandle);

            //get the window name (this would usually contain the TITLE of the window
            //that would match
            if (string.IsNullOrWhiteSpace(winName))
            {
                Debug("   winName should not be empty. Skipping...");
                return;
            }

            //first compile the window name to replace all KeePass elements
            var matchTemplate = SprEngine.Compile(winName, new SprContext(e.Entry, e.Database, SprCompileFlags.All));

            //pull out any exe or ctl parameters
            //all occurrences of each tag are honored
            var exeParams = getParams(ref matchTemplate, "exe");
            var ctlParams = getParams(ref matchTemplate, "ctl");

            //without any tags this association is plain KeePass matching,
            //nothing for the Disambiguator to do (KeePass itself handles it)
            if (exeParams.Count == 0 && ctlParams.Count == 0) return;

            //First, the winName must match to be considered
            //an empty title part (only tags) matches any window title, and an
            //empty target window title is allowed (e.g. Windows App / WAM sign-in dialogs)
            var title = e.TargetWindowTitle ?? string.Empty;
            if (string.IsNullOrWhiteSpace(matchTemplate))
                match = true;
            else
                match = IsAMatch(title, matchTemplate, true);
            if (!match)
            {
                Debug("   Window Title '{0}' did not match", title);
                return;
            }

            if (_matchAllTags)
            {
                //title AND every {exe:} AND every {ctl:} must match
                foreach (var exeParam in exeParams)
                {
                    if (!MatchExe(exeParam)) return;
                }

                //cheap checks passed, now check the child controls (expensive, on demand)
                foreach (var ctlParam in ctlParams)
                {
                    match = MatchOnControlTree(ctlParam);
                    Debug("   {0} on ctlParam: {1}", ((match) ? "MATCHED" : "No match"), ctlParam);
                    if (!match) return;
                }
                match = true;
            }
            else
            {
                //default: title AND (any {exe:} OR any {ctl:}) must match
                match = exeParams.Any(MatchExe);

                //no EXE match, so check for any child control matches (expensive, on demand)
                if (!match)
                {
                    foreach (var ctlParam in ctlParams)
                    {
                        match = MatchOnControlTree(ctlParam);
                        Debug("   {0} on ctlParam: {1}", ((match) ? "MATCHED" : "No match"), ctlParam);
                        if (match) break;
                    }
                }
                if (!match) return;
            }

            //if reporting is on we DO NOT want to match
            //!!!!NOTE!!!! Other keePass key entries +may still match+ if reporting is ON and could thus perform autotype!
            Debug("   Sequence {0}", ((match) ? "MATCHED." : "did not match."));
            if (match)
            {
                if (!_report)
                {
                    Debug("   Adding Sequence to found list");
                    e.AddSequence(string.IsNullOrEmpty(sequence) ? e.Entry.GetAutoTypeSequence() : sequence);
                    _matchCount++;
                }
                else
                {
                    Debug("   Reporting on, so actual matching is disabled.");
                }
            }
        }


        /// <summary>
        /// Check a single {exe:} parameter against the executable of the target window
        /// </summary>
        private bool MatchExe(string exeParam)
        {
            bool match;
            Debug("   Searching for EXE tag '{0}'", exeParam);
            if (exeParam.Contains(@"\"))
            {
                //parameter looks like it's got a path element, so compare to the whole exeName
                match = (IsAMatch(_exePath, exeParam));
            }
            else
            {
                //no path element, so just compare to the exe filename
                //check if there's an ext specified
                if (!exeParam.Contains("."))
                {
                    //add an exe extension by default if none specified
                    exeParam += ".exe";
                }
                match = (IsAMatch(_exeFile, exeParam));
            }
            Debug("   Executable path '{0}' {1} match '{2}'", _exePath, ((match) ? "did" : "did not"), exeParam);
            return match;
        }


        /// <summary>
        /// Scan the already generated list of UIElements for the current target of this Autotype
        /// invocation, looking for any control matches
        /// </summary>
        /// <param name="uiElements"></param>
        /// <param name="ctlParam"></param>
        /// <returns>true if a match is detected</returns>
        private bool MatchOnControlTree(string ctlParam)
        {
            Debug("   Scanning control tree using ctlParam '{0}'", ctlParam);

            //control tree and texts are resolved on demand, within a time budget
            var uiElements = EnsureControlTree();

            Action<UIElement> logMatch = (i) => { Debug("      Matched on ID:'{0}' Name:'{1}'  Class:'{2}'  Type:'{3}'  Text: '{4}'", i.ID, i.Name, i.Class, i.Type, i.Text); };

            //implemented this way to facilitate short-circuiting on first match and logging
            //cheap properties of all controls first, the expensive text only afterwards
            foreach (var u in uiElements)
            {
                if (IsAMatch(u.ID, ctlParam)) { logMatch(u); return true; }
                if (IsAMatch(u.Name, ctlParam)) { logMatch(u); return true; }
                if (IsAMatch(u.Class, ctlParam)) { logMatch(u); return true; }
                if (IsAMatch(u.Type, ctlParam)) { logMatch(u); return true; }
            }
            foreach (var u in uiElements)
            {
                if (IsAMatch(EnsureText(u), ctlParam)) { logMatch(u); return true; }
            }

            Debug("      No Match Found");
            return false;
        }


        /// <summary>
        /// used to cache and precompute regex's
        /// </summary>
        private static Dictionary<string, Regex> _regexes = new Dictionary<string, Regex>();

        /// <summary>
        /// Parse a {} delimited named parameter from a string
        /// Only honor the first instance
        /// </summary>
        /// <param name="value"></param>
        /// <param name="key"></param>
        /// <returns></returns>
        public string getParam(ref string value, string key)
        {
            string param = string.Empty;
            var rx = GetParamRegex(key);
            var rxMatches = rx.Matches(value);
            //there really should only be one match in the string
            if (rxMatches.Count == 1)
            {
                Match rxMatch = rxMatches[0];
                var rxGroup = rxMatch.Groups["paramValue"];
                param = rxGroup.Value;
                value = value.Substring(0, rxMatch.Index) + value.Substring(rxMatch.Index + rxMatch.Length);
            }
            return param;
        }


        /// <summary>
        /// parse ALL {key:value} parameters from a string and remove them from it
        /// </summary>
        public List<string> getParams(ref string value, string key)
        {
            var result = new List<string>();
            var rxMatches = GetParamRegex(key).Matches(value);
            //remove back to front so the indices stay valid
            for (int i = rxMatches.Count - 1; i >= 0; i--)
            {
                var rxMatch = rxMatches[i];
                result.Insert(0, rxMatch.Groups["paramValue"].Value);
                value = value.Remove(rxMatch.Index, rxMatch.Length);
            }
            return result;
        }


        /// <summary>
        /// the parameter regex is cached per key
        /// </summary>
        private static Regex GetParamRegex(string key)
        {
            Regex rx;
            if (!_regexes.TryGetValue(key, out rx))
            {
                rx = new Regex(string.Format("\\{{{0}:(?<paramValue>.*?)\\}}", key), RegexOptions.IgnoreCase);
                _regexes[key] = rx;
            }
            return rx;
        }


        /// <summary>
        /// Parse a {} delimited named flag from a string
        /// Only honor the first instance.
        /// A flag is just a name in {}
        /// </summary>
        /// <param name="value"></param>
        /// <param name="key"></param>
        /// <returns></returns>
        public bool getFlag(ref string value, string key)
        {
            string param = string.Empty;
            var rx = new Regex(string.Format("\\{{{0}\\}}", key), RegexOptions.IgnoreCase);
            var rxmatches = rx.Matches(value);
            //there really should only be one match in the string
            if (rxmatches.Count == 1)
            {
                Match rxmatch = rxmatches[0];
                //remove the flag from the input string
                value = value.Substring(0, rxmatch.Index) + value.Substring(rxmatch.Index + rxmatch.Length);
                return true;
            }
            return false;
        }


        /// <summary>
        /// Checks a string value for a match against the matchPattern
        /// </summary>
        /// <param name="value"></param>
        /// <param name="matchPattern"></param>
        /// <returns></returns>
        private bool IsAMatch(string value, string matchPattern, bool allowEmptyValue = false)
        {
            if (value == null) return false;
            if (value.Length == 0 && !allowEmptyValue) return false;
            if (string.IsNullOrEmpty(matchPattern)) return false;

            //check if the targetName is actually a regex
            // it'll be "//regex here//" if it is
            bool bRegex = matchPattern.StartsWith(@"//") && matchPattern.EndsWith(@"//") && (matchPattern.Length > 4);
            Regex objRegex = null;
            if (bRegex)
            {
                //compiled regexes are cached (null = not a valid regex)
                if (!_patternRegexes.TryGetValue(matchPattern, out objRegex))
                {
                    //attempt to compile the regex
                    try
                    {
                        objRegex = new Regex(matchPattern.Substring(2, matchPattern.Length - 4), RegexOptions.IgnoreCase);
                    }
                    catch (Exception)
                    {
                        //if it fails to compile, assume it's NOT a regex
                        objRegex = null;
                    }
                    _patternRegexes[matchPattern] = objRegex;
                }
                bRegex = (objRegex != null);
            }

            var match = false;
            //if we've got a regex
            if (bRegex)
            {
                //try to match as a regex
                match = (objRegex.IsMatch(value));
                Debug("   Matching '{0}' to '{1}' as regex resulted in {2}", value, matchPattern, match ? "!!!MATCH!!!" : "no match");
            }
            else
            {
                //otherwise just use simple matching
                match = StrUtil.SimplePatternMatch(matchPattern, value, StrUtil.CaseIgnoreCmp);
                Debug("   Matching '{0}' to '{1}' as pattern resulted in {2}", value, matchPattern, match ? "!!!MATCH!!!" : "no match");
            }

            return match;
        }


        [DllImport("kernel32.dll", SetLastError = true)]
        [ReliabilityContract(Consistency.WillNotCorruptState, Cer.Success)]
        [SuppressUnmanagedCodeSecurity]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(UIntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryFullProcessImageName([In] UIntPtr hProcess, [In] int dwFlags, [Out] StringBuilder lpExeName, out int lpdwSize);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern UIntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, UIntPtr dwProcessId);

        private static string GetExecutablePath(UIntPtr dwProcessId)
        {
            StringBuilder buffer = new StringBuilder(1024);

            const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
            UIntPtr hprocess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, dwProcessId);
            if (hprocess != UIntPtr.Zero)
            {
                try
                {
                    int size = buffer.Capacity;
                    if (QueryFullProcessImageName(hprocess, 0, buffer, out size))
                    {
                        return buffer.ToString();
                    }
                }
                finally
                {
                    CloseHandle(hprocess);
                }
            }
            return string.Empty;
        }


        [DllImport("user32.dll", SetLastError = true)]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out UIntPtr lpdwProcessId);
        private string getExecutableFromHwnd(IntPtr hWnd)
        {
            var lpdwProcessId = new UIntPtr();
            var procId = GetWindowThreadProcessId(hWnd, out lpdwProcessId);
            return GetExecutablePath(lpdwProcessId);
        }


        /// <summary>
        /// called when KeePass is closing
        /// </summary>
        public override void Terminate()
        {
            Debug("KeePass terminating");

            AutoType.SequenceQuery -= AutoType_SequenceQuery;
            AutoType.SequenceQueriesBegin -= AutoType_SequenceQueriesBegin;
            AutoType.SequenceQueriesEnd -= AutoType_SequenceQueriesEnd;

            //make sure this form (if it exists) is closed.
            Debug("Releasing Report form");
            TestOutput.Release();
        }


        private static string _logFile;
        private static string LogFile
        {
            get
            {
                if (_logFile != null) return _logFile;

                _logFile = Path.Combine(System.Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "Disambiguator.log");
                return _logFile;
            }
        }


        /// <summary>
        /// Simple logging function
        /// </summary>
        /// <param name="template"></param>
        /// <param name="args"></param>
        internal static void Debug(string template, params object[] args)
        {
            if (_loggingOn)
            {
                try
                {
                    var buf = template;
                    if (args != null && args.Length > 0)
                    {
                        try
                        {
                            buf = string.Format(buf, args);
                        }
                        catch { }
                    }
                    //may now be called from the UI Automation background thread too
                    lock (_logLock)
                    {
                        File.AppendAllText(LogFile, string.Format("{0} {1}\r\n", DateTime.Now, buf));
                    }
                }
                catch { }
            }
        }


        /// <summary>
        /// Write an empty line to the report
        /// </summary>
        private void ReportWrite() { ReportWrite(""); }


        /// <summary>
        /// Write a line to the report output window with formatting
        /// </summary>
        /// <param name="template"></param>
        /// <param name="args"></param>
        private void ReportWrite(string template, params object[] args)
        {
            if (!string.IsNullOrEmpty(template)) Debug("REPORT: " + template, args);

            if (_report)
            {
                TestOutput.WriteLine(template, args);
            }
        }

        private void ReportWrite(string indent, UIElement uiElement)
        {
            if (_report && uiElement != null)
            {
                ReportWrite("{0}WindowID: {1}", indent, uiElement.ID);
                ReportWrite("{0}  Bounds: {1},{2},{3},{4}", indent, uiElement.Bounds.X, uiElement.Bounds.Y, uiElement.Bounds.Width, uiElement.Bounds.Height);
                ReportWrite("{0}  Name  : {1}", indent, uiElement.Name);
                ReportWrite("{0}  Class : {1}", indent, uiElement.Class);
                ReportWrite("{0}  Text  : {1}", indent, uiElement.Text);
                ReportWrite("{0}  Type  : {1}", indent, uiElement.Type);
            }
        }
    }


    internal class UIElement
    {
        public IntPtr hWnd { get; set; }
        public string ID { get; set; }
        public string Name { get; set; }
        public string Class { get; set; }
        public string Text { get; set; }
        public bool TextResolved { get; set; }
        public string Type { get; set; }
        public Rectangle Bounds { get; set; }
        public AutomationElement uiaObject { get; set; }
        }
}