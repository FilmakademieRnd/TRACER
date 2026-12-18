/*
-----------------------------------------------------------------------------------
TRACER FOUNDATION -
Toolset for Realtime Animation, Collaboration & Extended Reality

Copyright (c) 2024 Filmakademie Baden-Wuerttemberg, Animationsinstitut R&D Labs
https://animationsinstitut.de 
https://github.com

TRACER FOUNDATION is a development by Filmakademie Baden-Wuerttemberg,
Animationsinstitut R&D Labs in the scope of the EU funded project
MAX-R (101070072) and funding on the own behalf of Filmakademie Baden-Wuerttemberg.
Former EU projects Dreamspace (610005) and SAUCE (780470) have inspired the
TRACER FOUNDATION development.

This program is distributed in the hope that it will be useful, but WITHOUT
ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS
FOR A PARTICULAR PURPOSE. See the MIT License for more details.
You should have received a copy of the MIT License along with this program;
if not go to https://opensource.org
-----------------------------------------------------------------------------------
*/

//! @file "SceneObjectComment.cs"
//! @brief Implementation of the TRACER SceneObjectComment for spatial comment threads.
//! @version 0

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using UnityEngine;

namespace tracer
{
    //!
    //! Data contract representing a single comment entry within a discussion thread.
    //!
    [DataContract]
    public class CommentEntry
    {
        //! Author of the comment.
        [DataMember] public string author;
        //! Timestamp of when the comment was created.
        [DataMember] public string timestamp;
        //! Content of the comment.
        [DataMember] public string text;
    }

    //!
    //! Engine-independent JSON serializer helper for comment lists using .NET standard libraries.
    //!
    public static class CommentSerializer
    {
        private static readonly DataContractJsonSerializer s_serializer =
            new DataContractJsonSerializer(typeof(List<CommentEntry>));

        //!
        //! Serializes a list of CommentEntry objects into a UTF-8 JSON string.
        //!
        public static string Serialize(List<CommentEntry> comments)
        {
            if (comments == null || comments.Count == 0)
                return string.Empty;

            using (MemoryStream ms = new MemoryStream())
            {
                s_serializer.WriteObject(ms, comments);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        //!
        //! Deserializes a JSON string into a list of CommentEntry objects.
        //!
        public static List<CommentEntry> Deserialize(string json)
        {
            if (string.IsNullOrEmpty(json))
                return new List<CommentEntry>();

            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (MemoryStream ms = new MemoryStream(bytes))
            {
                return (List<CommentEntry>)s_serializer.ReadObject(ms) ?? new List<CommentEntry>();
            }
        }
    }

    //!
    //! Implementation of the TRACER SceneObjectComment, representing a spatial comment pin
    //! with a synchronized discussion history.
    //!
    [DisallowMultipleComponent]
    public class SceneObjectComment : SceneObject
    {
        //!
        //! Serialized JSON string containing the comment thread of this pin.
        //!
        public ClassParameter<string> comments;

        //!
        //! Flag determining whether the comment thread is marked as resolved.
        //!
        public Parameter<bool> isResolved;

        //!
        //! Factory to create a new SceneObjectComment and attach it to a GameObject.
        //!
        //! @param parent The GameObject the new SceneObjectComment will be attached to.
        //! @param sceneID The scene ID for the new SceneObjectComment.
        //!
        public static new SceneObjectComment Attach(GameObject parent, byte sceneID = 254)
        {
            SceneObjectComment obj = parent.AddComponent<SceneObjectComment>();
            obj.Init(sceneID);

            return obj;
        }

        //!
        //! Initializes the parameters of the SceneObjectComment.
        //!
        protected override void InitParameter()
        {
            base.InitParameter();

            comments = new ClassParameter<string>("", "comments", this);
            comments.hasChanged += updateComments;

            isResolved = new Parameter<bool>(false, "isResolved", this);
            isResolved.hasChanged += updateResolved;
        }

        //!
        //! Function called when Unity emits its OnDestroy event.
        //!
        public override void OnDestroy()
        {
            base.OnDestroy();
            comments.hasChanged -= updateComments;
            isResolved.hasChanged -= updateResolved;
        }

        //!
        //! Emits hasChanged when the comment JSON parameter updates.
        //!
        private void updateComments(object sender, string json)
        {
            emitHasChanged(sender as AbstractParameter);
        }

        //!
        //! Emits hasChanged when the resolved flag updates.
        //!
        private void updateResolved(object sender, bool resolved)
        {
            emitHasChanged(sender as AbstractParameter);
        }

        //!
        //! Adds a new comment entry to the thread and triggers network synchronization.
        //!
        //! @param author The name of the user adding the comment.
        //! @param text The comment message.
        //!
        public void AddComment(string author, string text)
        {
            List<CommentEntry> history = GetCommentHistory();
            history.Add(new CommentEntry
            {
                author = author,
                timestamp = DateTime.UtcNow.ToString("o"),
                text = text
            });

            comments.value = CommentSerializer.Serialize(history);
        }

        //!
        //! Deserializes and returns the current list of comments.
        //!
        //! @return A list of CommentEntry items in chronological order.
        //!
        public List<CommentEntry> GetCommentHistory()
        {
            return CommentSerializer.Deserialize(comments.value);
        }
    }
}
