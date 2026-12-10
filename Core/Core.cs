/*
-----------------------------------------------------------------------------------
TRACER FOUNDATION -
Toolset for Realtime Animation, Collaboration & Extended Reality

Copyright (c) 2024 Filmakademie Baden-Wuerttemberg, Animationsinstitut R&D Labs
https://research.animationsinstitut.de/tracer 
https://github.com/FilmakademieRnd/TRACER

TRACER FOUNDATION is a development by Filmakademie Baden-Wuerttemberg,
Animationsinstitut R&D Labs in the scope of the EU funded project
MAX-R (101070072) and funding on the own behalf of Filmakademie Baden-Wuerttemberg.
Former EU projects Dreamspace (610005) and SAUCE (780470) have inspired the
TRACER FOUNDATION development.

This program is distributed in the hope that it will be useful, but WITHOUT
ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS
FOR A PARTICULAR PURPOSE. See the MIT License for more details.
You should have received a copy of the MIT License along with this program;
if not go to https://opensource.org/licenses/MIT
-----------------------------------------------------------------------------------
*/

//! @file "_core.cs"
//! @brief TRACER _core implementation. Central class for TRACER initalization. Manages all Tracer Managers and their modules.
//! @author Simon Spielmann
//! @author Jonas Trottnow
//! @version 0
//! @date 01.03.2022

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace tracer
{
    //!
    //! Central class for TRACER initalization.
    //! Manages all Tracer Managers and their modules.
    //!
    public class Core : CoreInterface
    {
        //!
        //! Class containing the cores settings.
        //! This is persistent data saved and loaded to/from disk.
        //!
        public class coreSettings : Settings
        {
            //!
            //! Default screen size (unused)
            //!
            public Vector2Int screenSize = new Vector2Int(1280, 720);
            //! 
            //! VSync on every frame.
            //!
            public int vSyncCount = 1;
            //! 
            //! Global frame rate in t per second.
            //! 
            public int framerate = 60;
            //! 
            //! Global frame rate in t per second.
            //! 
            public int framerateLow = 10;
        }
        //!
        //! The _core settings.
        //!
        private Settings _settings;
        //!
        //! Getter and setter for the _core settings.
        //!
        public coreSettings settings
        {
            get => (coreSettings)_settings; 
            set => _settings = value;
        }
        //!
        //! Flag determining wether the Tracer instance acts as a server or client.
        //!
        public bool isServer = false;
        //!
        //! The current local time stores as value between 0 and 255.
        //!
        private byte m_time = 0;
        //!
        //! The current local time stores as value between 0 and 255.
        //!
        public byte time
        {
            set => m_time = value;
            get => m_time;
        }
        //!
        //! The base for the number of time steps the System uses.
        //!
        private static readonly int s_timestepsBase = 128;
        //!
        //! The max value for the local time (multiples of framerate).
        //!
        private byte m_timesteps;
        //!
        //! The max value for the local time.
        //!
        public byte timesteps => m_timesteps;

        private static ClassParameter<string> s_logParameter;
        public ClassParameter<string> logParameter => s_logParameter;
        
        public string deepLink;
        //!
        //! The global dictionary of parameter objects.
        //! The structure is Dictionary<client/scene ID, Dictionary<ParameterObject ID, ParameterObject>>
        //!
        private readonly Dictionary<byte, SortedList<short, ParameterObject>> m_parameterObjectList = new Dictionary<byte, SortedList<short, ParameterObject>>();
        //!
        //! Getter for the parameter object list.
        //!
        //! @return A reference to the parameter object list.
        //!
        public IReadOnlyDictionary<byte, SortedList<short, ParameterObject>> parameterObjectList => m_parameterObjectList;
        //!
        //! The current orientation of the device;
        //!
        private DeviceOrientation m_orientation;
        // Reusable StringBuilder to prevent mass heap allocations during logging
        private readonly StringBuilder m_logBuilder = new StringBuilder(512);
        private int m_logNewLineCount = 0;
        //!
        //! Event invoked when an Unity Update() callback is triggered.
        //!
        public event EventHandler updateEvent;
        //!
        //! Event invoked when an Unity Awake() callback is triggered.
        //!
        public event EventHandler awakeEvent;
        //!
        //! Event invoked after the awakeEvent is triggered.
        //!
        public event EventHandler lateAwakeEvent;
        //!
        //! Event invoked when an Unity Start() callback is triggered.
        //!
        public event EventHandler startEvent;
        //!
        //! Event invoked when Tracer's global timer ticks.
        //!
        public event EventHandler timeEvent;
        //!
        //! Event invoked when the device orientation has changed
        //!
        public event EventHandler<float> orientationChangedEvent;
        //!
        //! Event invoked every second.
        //!
        public event EventHandler<byte> syncEvent;
        //!
        //! Event invoked when a ParameterObject has been added.
        //!
        public event EventHandler<ParameterObject> parameterObjectAdded;
        //!
        //! Event invoked when a ParameterObject has been renoved.
        //!
        public event EventHandler<ParameterObject> parameterObjectRemoved;

        //public event  EventHandler<string> QrCodeReady;
        [SerializeField] public bool useRandomCID = false;

        //!
        //! Unity's Awake callback, used for Initialization of all Managers and modules.
        //!
        void Awake()
        {
            // enable/disable logging
#if UNITY_EDITOR
            UnityEngine.Debug.unityLogger.logEnabled = true;
#else
            if(!UnityEngine.Debug.isDebugBuild){
                Helpers.Log("Warning, Unity Logging has been disabled, look at Core.cs!", Helpers.logMsgType.WARNING);
                UnityEngine.Debug.unityLogger.logEnabled = false;
            }else{
                UnityEngine.Debug.unityLogger.logEnabled = true;
                // Prevents the screen from dimming and turning off
                Screen.sleepTimeout = SleepTimeout.NeverSleep;
            }
#endif

            Application.logMessageReceived += updateLog;
            s_logParameter = new ClassParameter<string>("", "logParameter");

            if (!string.IsNullOrEmpty(Application.absoluteURL))
            {
                deepLink = Application.absoluteURL;
            }

            _settings = new coreSettings();
            
            // time steps
            int currentFramerate = settings.framerate > 0 ? settings.framerate : 60; // Guard against Division by Zero
            int calculatedSteps = (s_timestepsBase / currentFramerate) * currentFramerate;
            if (calculatedSteps <= 0)
                calculatedSteps = currentFramerate;
            m_timesteps = (byte)Mathf.Min(calculatedSteps, 255);

            // Create network manager
            NetworkManager networkManager = new NetworkManager(typeof(NetworkManagerModule), this);
            m_managerList.Add(typeof(NetworkManager), networkManager);

            //Create scene manager
            SceneManager sceneManager = new SceneManager(typeof(SceneManagerModule), this);
            m_managerList.Add(typeof(SceneManager), sceneManager);

            //Create UI manager
            UIManager uiManager = new UIManager(typeof(UIManagerModule), this);
            m_managerList.Add(typeof(UIManager), uiManager);

            //Create Input manager
            InputManager inputManager = new InputManager(typeof(InputManagerModule), this);
            m_managerList.Add(typeof(InputManager), inputManager);

            //Create Animation manager
            AnimationManager animationManager = new AnimationManager(typeof(AnimationManagerModule), this);
            m_managerList.Add(typeof(AnimationManager), animationManager);

            //Initialize the EvaluationHelper (Unity Specific!)
            EvaluationHelper.Instance.Init(this);

            LoadSettings();

            settings.screenSize.x = Screen.currentResolution.width;
            settings.screenSize.y = Screen.currentResolution.height;

            awakeEvent?.Invoke(this, new EventArgs());
            lateAwakeEvent?.Invoke(this, new EventArgs());
        }

        void updateLog(string logString, string stackTrace, LogType type)
        {
            if (m_logNewLineCount > 20)
            {
                m_logBuilder.Clear();
                m_logBuilder.Append(logString);
                m_logNewLineCount = 0;
            }
            else
            {
                if (m_logBuilder.Length > 0)
                {
                    m_logBuilder.Append('\n');
                    m_logNewLineCount++;
                }
                m_logBuilder.Append(logString);
            }

            s_logParameter.value = m_logBuilder.ToString();
        }

        //!
        //! Unity's Start callback, used for Late initialization.
        //!
        void Start()
        {
            // Sync framerate to monitors refresh rate
            QualitySettings.vSyncCount = settings.vSyncCount;
            Application.targetFrameRate = settings.framerateLow;

            m_orientation = Input.deviceOrientation;

            InvokeRepeating("checkDeviceOrientation", 0f, 1f);
            InvokeRepeating("updateTime", 0f, Mathf.FloorToInt(1000f / settings.framerate) / 1000f); // computation to match the ms int scala of an QtTimer used in SyncServer

            startEvent?.Invoke(this, new EventArgs());
        }

        public void StartSync()
        {
            InvokeRepeating("pingDataHub", 0f, 1f);
        }
        
        //!
        //! Unity's OnDestroy callback, used to invoke a destroy event to inform TRACER modules.
        //!
        private void OnDestroy()
        {
            SaveSettings();

            foreach (Manager manager in m_managerList.Values)
                manager.Cleanup();

            m_managerList.Clear();
        }

        //!
        //! Unity's Update callback, used to invoke a update event to inform TRACER modules.
        //!
        private void Update()
        {
            //QualitySettings.vSyncCount = 1;
            updateEvent?.Invoke(this, EventArgs.Empty);
        }

        private int m_fpsRequestCount = 0;
        private CancellationTokenSource m_cts;

        public async Task speedUpFPSTime()
        {
            if (Application.targetFrameRate == settings.framerate) return;

            Application.targetFrameRate = settings.framerate;
            Interlocked.Increment(ref m_fpsRequestCount);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), m_cts.Token);
            }
            catch (OperationCanceledException) { return; }

            if (Interlocked.Decrement(ref m_fpsRequestCount) == 0)
            {
                Application.targetFrameRate = settings.framerate;
            }
        }

        public void speedUpFPS()
        {
            Application.targetFrameRate = settings.framerate;
        }

        public void speedDownFPS()
        {
            Application.targetFrameRate = settings.framerateLow;
        }


        private void checkDeviceOrientation()
        {
            if (Input.deviceOrientation != m_orientation)
            {
                orientationChangedEvent.Invoke(this, 0f);
                /// [DEACTIVATED BACAUSE WE DONT USE PORTAIT MODE] ///
                //Debug.Log("ORIENTATION CHANGED TO: " + Input.deviceOrientation);
                //Camera mainCamera = Camera.main;
                //if ((Input.deviceOrientation == DeviceOrientation.Portrait &&
                //     (m_orientation == DeviceOrientation.LandscapeLeft ||
                //      m_orientation == DeviceOrientation.LandscapeRight))
                //      ||
                //     ((Input.deviceOrientation == DeviceOrientation.LandscapeLeft ||
                //      Input.deviceOrientation == DeviceOrientation.LandscapeRight) &&
                //     m_orientation == DeviceOrientation.Portrait))
                //{
                //    mainCamera.aspect = 1f / mainCamera.aspect;
                //}
                m_orientation = Input.deviceOrientation;
            }
        }

        //!
        //! Function for increasing and resetting the time variable.
        //!
        private void updateTime()
        {
            timeEvent?.Invoke(this, EventArgs.Empty);
            m_time = (byte)((m_time + 1) % m_timesteps);
        }

        //!
        //! Function that triggers the Tracer to Datahub ping messages.
        //!
        private void pingDataHub()
        {
            syncEvent?.Invoke(this, (byte)m_time);
        }

        //!
        //! Function to save the modules- and _core settins to disk.
        //!
        private void SaveSettings()
        {
            foreach (Manager manager in getManagers())
                if (manager._settings != null)
                    Save(Application.persistentDataPath, manager._settings);

            Save(Application.persistentDataPath, _settings);
        }

        //!
        //! Function to load the modules- and _core settins from disk.
        //!
        private void LoadSettings()
        {
            foreach (Manager manager in getManagers())
                if (manager._settings != null)
                    Load(Application.persistentDataPath, ref manager._settings);

            Load(Application.persistentDataPath, ref _settings);
        }

        //!
        //! Function to serialize settings and write it to disk.
        //!
        internal void Save(string path, Settings settings)
        {
            string filepath = Path.Combine(path, settings.GetType().ToString() + ".cfg");
            File.WriteAllText(filepath, JsonUtility.ToJson(settings));
            Helpers.Log("Settings saved to: " + filepath);
        }

        //!
        //! Function to read settings from disk and deserialze it to a Settings class.
        //!
        internal void Load(string path, ref Settings settings)
        {
            string filepath = Path.Combine(path, settings.GetType() + ".cfg");
            if (File.Exists(filepath))
                settings = (Settings)JsonUtility.FromJson(File.ReadAllText(filepath), settings.GetType());
        }

        //!
        //! Function for adding parameter objects to the prameter object list.
        //!
        //! @parameterObject The parameter object to be added to the parameter object list.
        //!
        internal void addParameterObject(ParameterObject parameterObject)
        {
            byte sceneID = parameterObject._sceneID;
            short poID = parameterObject._id;

            if (!m_parameterObjectList.TryGetValue(sceneID, out var sceneObjects))
            {
                sceneObjects = new SortedList<short, ParameterObject>();
                m_parameterObjectList.Add(sceneID, sceneObjects);
            }

            if (sceneObjects.ContainsKey(poID))
            {
                Helpers.Log($"Parameter object List in scene ID: {sceneID} already contains the Parameter Object.", Helpers.logMsgType.WARNING);
                return;
            }

            sceneObjects.Add(poID, parameterObject);
            parameterObjectAdded?.Invoke(this, parameterObject);
        }

        public void removeParameterObject(ParameterObject parameterObject)
        {
            byte sceneID = parameterObject._sceneID;
            short poID = parameterObject._id;

            if (!m_parameterObjectList.TryGetValue(sceneID, out SortedList<short, ParameterObject> sceneObjects))
            {
                Helpers.Log($"Deletion of parameterObject (Scene: {sceneID}) not possible, object cannot be found in Dictionary!", Helpers.logMsgType.WARNING);
                return;
            }

            if (!sceneObjects.Remove(poID))
                Helpers.Log($"Deletion of parameterObject (ID: {poID}) not possible, object cannot be found in Dictionary!", Helpers.logMsgType.WARNING);
            else
                parameterObjectRemoved?.Invoke(this, parameterObject);
        }

        //!
        //! Function that returns a parameter object based in the given scene and object ID.
        //!
        //! @param poID The ID of the parameter object to be returned.
        //! @param sceneID The ID of the scene containing the parameter object to be returned.
        //! @return The corresponding parameter object to the gevien IDs.
        //!
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ParameterObject getParameterObject(byte sceneID, short poID)
        {
            if (poID < 1)
                return null;

            if (m_parameterObjectList.TryGetValue(sceneID, out SortedList<short, ParameterObject> sceneObjects))
                if (sceneObjects.TryGetValue(poID, out var parameterObject))
                    return parameterObject;

            return null;
        }

        //!
        //! Function that returns a list containing all parameter objects.
        //!
        //! @return The list containing all parameter objects.
        //!
        public List<ParameterObject> getAllParameterObjects()
        {
            int totalCount = 0;
            foreach (var dict in m_parameterObjectList.Values)
                totalCount += dict.Count;

            List<ParameterObject> returnvalue = new List<ParameterObject>(totalCount);

            foreach (SortedList<short, ParameterObject> dict in m_parameterObjectList.Values)
                foreach (ParameterObject parameterObject in dict.Values)
                    returnvalue.Add(parameterObject);

            return returnvalue;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public short getNextFreeID(byte sceneID)
        {
            if (!m_parameterObjectList.TryGetValue(sceneID, out SortedList<short, ParameterObject> sceneObjects) || sceneObjects.Count == 0)
                return 0; 

            short highestID = sceneObjects.Keys[sceneObjects.Count - 1];

            if (highestID == sceneObjects.Count - 1)
            {
                if (highestID == short.MaxValue)
                {
                    Helpers.Log("No free ID's available!", Helpers.logMsgType.ERROR);
                    return 0;
                }
                return (short)(highestID + 1);
            }

            for (int i = 0; i < sceneObjects.Count; i++)
                if (sceneObjects.Keys[i] != i)
                    return (short) i; 

            return 0;
        }
    }
}