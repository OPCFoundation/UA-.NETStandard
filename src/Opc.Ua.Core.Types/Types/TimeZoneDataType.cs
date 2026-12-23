// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    public partial class TimeZoneDataType
    {
        /// <summary>
        /// Returns the TimeZone information for the current local time.
        /// </summary>
        /// <returns>The TimeZone information for the current local time.</returns>
        public static TimeZoneDataType Local
        {
            get
            {
                DateTime nowUtc = DateTime.UtcNow;
                TimeZoneInfo timeZone = TimeZoneInfo.Local;
                return new TimeZoneDataType
                {
                    Offset = (short)timeZone.GetUtcOffset(nowUtc).TotalMinutes,
                    DaylightSavingInOffset = timeZone.IsDaylightSavingTime(nowUtc)
                };
            }
        }
    }
}
